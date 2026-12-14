use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::{c_void, OsString};
use std::fs;
use std::io::Read;
use std::os::windows::ffi::OsStringExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread;

use crate::win32::*;

/// Owned byte buffer returned across FFI; free with `dt_free_byte_buffer`.
#[repr(C)]
pub struct NativeByteBuffer {
    pub data: *mut u8,
    pub len: u32,
}

/// Per-directory output from `dt_fast_measure_dirs_batch`.
#[repr(C)]
#[derive(Default, Debug, Clone, Copy)]
pub struct FastBatchMeasureItem {
    pub total_bytes: u64,
    pub total_files: u64,
    pub total_dirs: u64,
    pub content_hash: u64,
    pub incomplete: u32,
    pub _pad: u32,
}

/// Per-worktree output from `dt_fast_scan_worktrees_batch`.
#[repr(C)]
#[derive(Default, Debug, Clone, Copy)]
pub struct FastWorktreeScanResult {
    pub total_bytes: u64,
    pub total_files: u64,
    pub total_dirs: u64,
    pub incomplete: u32,
    pub dirty_count: i32,
    pub status_resolved: u32,
    pub fallback_reason: u32,
}

pub const FALLBACK_NONE: u32 = 0;
pub const FALLBACK_NO_HEAD_TREE: u32 = 1;
pub const FALLBACK_INDEX_PARSE: u32 = 2;
pub const FALLBACK_CACHE_TREE_MISMATCH: u32 = 3;
pub const FALLBACK_SPECIAL_INDEX_ENTRY: u32 = 4;
pub const FALLBACK_GITATTRIBUTES_FILTER: u32 = 5;
pub const FALLBACK_UNTRACKED_REPARSE: u32 = 6;
pub const FALLBACK_IO_ERROR: u32 = 7;
pub const FALLBACK_SUBMODULE: u32 = 8;

pub const SCAN_FLAG_MEASURE_SIZE: u32 = 1 << 0;
pub const SCAN_FLAG_CHECK_STATUS: u32 = 1 << 1;
pub const SCAN_FLAG_AUTOCRLF: u32 = 1 << 2;

pub type BatchMeasureProgressCb = extern "C" fn(index: u32, total_bytes: u64, user_data: *mut c_void);
pub type WorktreeScanProgressCb =
    extern "C" fn(index: u32, total_bytes: u64, dirty_count: i32, status_resolved: u32, user_data: *mut c_void);

pub fn box_byte_buffer(data: Vec<u8>) -> *mut NativeByteBuffer {
    let len = data.len() as u32;
    let mut boxed = data.into_boxed_slice();
    let ptr = boxed.as_mut_ptr();
    std::mem::forget(boxed);
    Box::into_raw(Box::new(NativeByteBuffer { data: ptr, len }))
}

pub unsafe fn free_byte_buffer(ptr: *mut NativeByteBuffer) {
    if ptr.is_null() {
        return;
    }
    let buf = Box::from_raw(ptr);
    if !buf.data.is_null() && buf.len > 0 {
        let _ = Box::from_raw(std::ptr::slice_from_raw_parts_mut(buf.data, buf.len as usize));
    }
}

fn write_u32(out: &mut Vec<u8>, v: u32) {
    out.extend_from_slice(&v.to_le_bytes());
}

fn write_str(out: &mut Vec<u8>, s: &str) {
    let b = s.as_bytes();
    write_u32(out, b.len() as u32);
    out.extend_from_slice(b);
}

#[derive(Debug, Clone)]
struct DiscoveredWorktree {
    admin_name: String,
    admin_dir: String,
    path: String,
    head_sha: String,
    branch: String,
    is_detached: bool,
    is_locked: bool,
    is_missing: bool,
    remote_branch_exists: bool,
}

#[derive(Debug, Clone)]
struct DiscoveredRepo {
    repo_path: String,
    repo_name: String,
    base_ref: String,
    base_tip_sha: String,
    remote_origin_url: String,
    autocrlf: bool,
    needs_git_fallback: bool,
    origin_branches: Vec<String>,
    all_ref_shas: Vec<String>,
    worktrees: Vec<DiscoveredWorktree>,
}

struct RepoRefsData {
    packed_refs: HashMap<String, String>,
    origin_branches: Vec<String>,
    all_ref_shas: Vec<String>,
    base_ref: String,
    base_tip_sha: String,
    remote_origin_url: String,
    autocrlf: Option<bool>,
    needs_git_fallback: bool,
}

/// Discovers all repositories with linked worktrees under `root_utf16` without spawning git.exe.
pub fn fast_discover_worktrees(
    root_utf16: &[u16],
    worker_count: usize,
    cancel_flag: Option<&AtomicBool>,
) -> *mut NativeByteBuffer {
    if root_utf16.is_empty() {
        return std::ptr::null_mut();
    }

    let root_str = String::from_utf16_lossy(root_utf16);
    let root_path = PathBuf::from(&root_str);
    if !root_path.is_dir() {
        return box_byte_buffer(0u32.to_le_bytes().to_vec());
    }

    let global_autocrlf = read_global_autocrlf();

    // Find top-level directories under root that have `.git\worktrees` as a directory.
    let mut candidate_repos: Vec<PathBuf> = Vec::new();
    if let Ok(entries) = fs::read_dir(&root_path) {
        for entry in entries.flatten() {
            let path = entry.path();
            let wt_dir = path.join(".git").join("worktrees");
            if wt_dir.is_dir() {
                candidate_repos.push(path);
            }
        }
    }
    candidate_repos.sort_by(|a, b| {
        a.to_string_lossy()
            .to_ascii_lowercase()
            .cmp(&b.to_string_lossy().to_ascii_lowercase())
    });

    if candidate_repos.is_empty() {
        return box_byte_buffer(0u32.to_le_bytes().to_vec());
    }

    let workers = if worker_count == 0 {
        let cores = thread::available_parallelism().map(|n| n.get()).unwrap_or(8);
        cores.clamp(2, 12).min(candidate_repos.len())
    } else {
        worker_count.clamp(1, 24).min(candidate_repos.len())
    };

    let next_idx = Arc::new(AtomicUsize::new(0));
    let repos_arc = Arc::new(candidate_repos);
    let results: Arc<Mutex<Vec<(usize, DiscoveredRepo)>>> = Arc::new(Mutex::new(Vec::new()));
    let ext_cancel_ptr = cancel_flag.map(|c| c as *const AtomicBool as usize).unwrap_or(0);

    let mut handles = Vec::with_capacity(workers);
    for _ in 0..workers {
        let next_idx = Arc::clone(&next_idx);
        let repos_arc = Arc::clone(&repos_arc);
        let results = Arc::clone(&results);
        handles.push(thread::spawn(move || loop {
            if ext_cancel_ptr != 0 {
                let ext = unsafe { &*(ext_cancel_ptr as *const AtomicBool) };
                if ext.load(Ordering::Relaxed) {
                    break;
                }
            }
            let idx = next_idx.fetch_add(1, Ordering::Relaxed);
            if idx >= repos_arc.len() {
                break;
            }
            if let Some(repo) = inspect_repo_worktrees(&repos_arc[idx], global_autocrlf) {
                results.lock().unwrap().push((idx, repo));
            }
        }));
    }

    for h in handles {
        let _ = h.join();
    }

    if cancel_flag.map(|c| c.load(Ordering::Relaxed)).unwrap_or(false) {
        return std::ptr::null_mut();
    }

    let mut discovered = Arc::try_unwrap(results).ok().unwrap().into_inner().unwrap();
    discovered.sort_by_key(|(idx, _)| *idx);

    let mut out = Vec::with_capacity(64 * 1024);
    write_u32(&mut out, discovered.len() as u32);
    for (_, repo) in discovered {
        write_str(&mut out, &repo.repo_path);
        write_str(&mut out, &repo.repo_name);
        write_str(&mut out, &repo.base_ref);
        write_str(&mut out, &repo.base_tip_sha);
        write_str(&mut out, &repo.remote_origin_url);
        out.push(if repo.autocrlf { 1 } else { 0 });
        out.push(if repo.needs_git_fallback { 1 } else { 0 });

        write_u32(&mut out, repo.origin_branches.len() as u32);
        for b in &repo.origin_branches {
            write_str(&mut out, b);
        }

        write_u32(&mut out, repo.all_ref_shas.len() as u32);
        for sha in &repo.all_ref_shas {
            write_str(&mut out, sha);
        }

        write_u32(&mut out, repo.worktrees.len() as u32);
        for wt in &repo.worktrees {
            write_str(&mut out, &wt.admin_name);
            write_str(&mut out, &wt.admin_dir);
            write_str(&mut out, &wt.path);
            write_str(&mut out, &wt.head_sha);
            write_str(&mut out, &wt.branch);
            out.push(if wt.is_detached { 1 } else { 0 });
            out.push(if wt.is_locked { 1 } else { 0 });
            out.push(if wt.is_missing { 1 } else { 0 });
            out.push(if wt.remote_branch_exists { 1 } else { 0 });
        }
    }

    box_byte_buffer(out)
}

/// Re-reads refs, base tip, remote origin URL, and origin branch list for a single repository.
pub fn fast_read_repo_refs(repo_utf16: &[u16]) -> *mut NativeByteBuffer {
    if repo_utf16.is_empty() {
        return std::ptr::null_mut();
    }
    let repo_str = String::from_utf16_lossy(repo_utf16);
    let repo_path = PathBuf::from(&repo_str);
    let git_dir = repo_path.join(".git");
    if !git_dir.is_dir() {
        return std::ptr::null_mut();
    }

    let global_autocrlf = read_global_autocrlf();
    let refs = load_repo_refs(&git_dir);

    let mut out = Vec::with_capacity(4096);
    write_str(&mut out, &refs.base_ref);
    write_str(&mut out, &refs.base_tip_sha);
    write_str(&mut out, &refs.remote_origin_url);
    out.push(if refs.autocrlf.unwrap_or(global_autocrlf) { 1 } else { 0 });
    out.push(if refs.needs_git_fallback { 1 } else { 0 });

    write_u32(&mut out, refs.origin_branches.len() as u32);
    for b in &refs.origin_branches {
        write_str(&mut out, b);
    }

    write_u32(&mut out, refs.all_ref_shas.len() as u32);
    for sha in &refs.all_ref_shas {
        write_str(&mut out, sha);
    }

    box_byte_buffer(out)
}

fn inspect_repo_worktrees(repo_path: &Path, global_autocrlf: bool) -> Option<DiscoveredRepo> {
    let git_dir = repo_path.join(".git");
    let wt_root = git_dir.join("worktrees");
    if !wt_root.is_dir() {
        return None;
    }

    let mut admin_dirs: Vec<(String, PathBuf)> = Vec::new();
    if let Ok(rd) = fs::read_dir(&wt_root) {
        for entry in rd.flatten() {
            let p = entry.path();
            if p.is_dir() {
                if let Some(name) = entry.file_name().to_str() {
                    admin_dirs.push((name.to_string(), p));
                }
            }
        }
    }

    if admin_dirs.is_empty() {
        return None;
    }

    admin_dirs.sort_by(|a, b| a.0.to_ascii_lowercase().cmp(&b.0.to_ascii_lowercase()));

    let refs_data = load_repo_refs(&git_dir);
    let mut needs_fallback = refs_data.needs_git_fallback;
    let mut origin_branches_found: HashSet<String> = refs_data.origin_branches.iter().cloned().collect();

    let mut worktrees = Vec::with_capacity(admin_dirs.len());
    for (admin_name, admin_dir) in admin_dirs {
        let gitdir_file = admin_dir.join("gitdir");
        let raw_gitdir = match fs::read_to_string(&gitdir_file) {
            Ok(s) => s.trim().to_string(),
            Err(_) => {
                needs_fallback = true;
                continue;
            }
        };
        if raw_gitdir.is_empty() {
            needs_fallback = true;
            continue;
        }

        let resolved_gitdir = resolve_worktree_gitdir(&admin_dir, &raw_gitdir);
        let wt_path = strip_trailing_dot_git(&resolved_gitdir);

        let head_file = admin_dir.join("HEAD");
        let raw_head = match fs::read_to_string(&head_file) {
            Ok(s) => s.trim().to_string(),
            Err(_) => {
                needs_fallback = true;
                String::new()
            }
        };

        let (head_sha, branch, is_detached) = if let Some(ref_target) = raw_head.strip_prefix("ref:") {
            let ref_name = ref_target.trim();
            let sha = resolve_ref_lazy(&git_dir, ref_name, &refs_data.packed_refs, 0).unwrap_or_default();
            let short_branch = ref_name.strip_prefix("refs/heads/").unwrap_or(ref_name).to_string();
            if sha.is_empty() {
                needs_fallback = true;
            }
            (sha, short_branch, false)
        } else if is_hex_sha(&raw_head) {
            (raw_head.to_ascii_lowercase(), String::new(), true)
        } else {
            needs_fallback = true;
            (String::new(), String::new(), true)
        };

        let is_locked = admin_dir.join("locked").exists();
        let wt_exists = Path::new(&wt_path).is_dir();
        let gitdir_exists = Path::new(&resolved_gitdir).exists();
        let is_missing = !wt_exists || !gitdir_exists;
        let remote_branch_exists = if !is_detached && !branch.is_empty() {
            let exists = check_origin_branch_exists(&git_dir, &branch, &refs_data.packed_refs);
            if exists {
                origin_branches_found.insert(branch.clone());
            }
            exists
        } else {
            false
        };

        worktrees.push(DiscoveredWorktree {
            admin_name,
            admin_dir: normalize_win_path(&admin_dir.to_string_lossy()),
            path: wt_path,
            head_sha,
            branch,
            is_detached,
            is_locked,
            is_missing,
            remote_branch_exists,
        });
    }

    if worktrees.is_empty() && !needs_fallback {
        return None;
    }

    let repo_path_str = normalize_win_path(&repo_path.to_string_lossy());
    let repo_name = repo_path
        .file_name()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_default();

    Some(DiscoveredRepo {
        repo_path: repo_path_str,
        repo_name,
        base_ref: refs_data.base_ref,
        base_tip_sha: refs_data.base_tip_sha,
        remote_origin_url: refs_data.remote_origin_url,
        autocrlf: refs_data.autocrlf.unwrap_or(global_autocrlf),
        needs_git_fallback: needs_fallback,
        origin_branches: origin_branches_found.into_iter().collect(),
        all_ref_shas: refs_data.all_ref_shas,
        worktrees,
    })
}

fn load_repo_refs(git_dir: &Path) -> RepoRefsData {
    let mut needs_fallback = git_dir.join("reftable").is_dir();
    let mut packed_refs: HashMap<String, String> = HashMap::new();

    // 1. Parse packed-refs (single file, sub-millisecond). Never recursively walk thousands of loose refs!
    if let Ok(packed) = fs::read_to_string(git_dir.join("packed-refs")) {
        for line in packed.lines() {
            let trimmed = line.trim();
            if trimmed.is_empty() || trimmed.starts_with('#') || trimmed.starts_with('^') {
                continue;
            }
            if let Some((sha, name)) = trimmed.split_once(' ') {
                if is_hex_sha(sha) && !name.is_empty() {
                    packed_refs.insert(name.trim().to_string(), sha.to_ascii_lowercase());
                }
            }
        }
    }

    // 2. Collect origin branches from packed-refs + shallow loose refs/remotes/origin (capped so huge remotes never stall).
    let mut origin_set: HashSet<String> = HashSet::new();
    let mut sha_set: HashSet<String> = HashSet::new();
    for (name, sha) in &packed_refs {
        if name.starts_with("refs/heads/") || name.starts_with("refs/remotes/") {
            sha_set.insert(sha.clone());
        }
        if let Some(branch) = name.strip_prefix("refs/remotes/origin/") {
            if branch != "HEAD" && !branch.is_empty() {
                origin_set.insert(branch.to_string());
            }
        }
    }

    // Collect loose origin branch names (filename check ONLY, zero file opens!).
    let mut loose_budget = 500usize;
    collect_loose_ref_names_only(
        &git_dir.join("refs").join("remotes").join("origin"),
        "",
        &mut origin_set,
        &mut loose_budget,
    );

    // 3. Resolve base_ref matching WorktreeAnalyzer.BuildRepositoryContextAsync exactly (at most 3 file reads!).
    let mut base_ref = String::new();
    if let Some(target) = read_loose_symref(git_dir, "refs/remotes/origin/HEAD") {
        base_ref = target.strip_prefix("refs/remotes/").unwrap_or(&target).to_string();
    } else {
        for cand in ["origin/master", "origin/main"] {
            let full = format!("refs/remotes/{cand}");
            if resolve_ref_lazy(git_dir, &full, &packed_refs, 0).is_some() {
                base_ref = cand.to_string();
                break;
            }
        }
    }

    let base_tip_sha = if !base_ref.is_empty() {
        let full = format!("refs/remotes/{base_ref}");
        resolve_ref_lazy(git_dir, &full, &packed_refs, 0).unwrap_or_default()
    } else {
        String::new()
    };

    // 4. Parse .git/config for [remote "origin"] url and [core] autocrlf.
    let (remote_origin_url, autocrlf, has_include) = parse_git_config(&git_dir.join("config"));
    if has_include && remote_origin_url.is_empty() {
        needs_fallback = true;
    }

    RepoRefsData {
        packed_refs,
        origin_branches: origin_set.into_iter().collect(),
        all_ref_shas: sha_set.into_iter().collect(),
        base_ref,
        base_tip_sha,
        remote_origin_url,
        autocrlf,
        needs_git_fallback: needs_fallback,
    }
}

fn collect_loose_ref_names_only(dir: &Path, prefix: &str, out: &mut HashSet<String>, budget: &mut usize) {
    if *budget == 0 {
        return;
    }
    let Ok(rd) = fs::read_dir(dir) else {
        return;
    };
    for entry in rd.flatten() {
        if *budget == 0 {
            return;
        }
        *budget -= 1;
        let name = entry.file_name().to_string_lossy().to_string();
        if name == "HEAD" && prefix.is_empty() {
            continue;
        }
        let full = if prefix.is_empty() {
            name
        } else {
            format!("{prefix}/{name}")
        };
        if let Ok(ft) = entry.file_type() {
            if ft.is_dir() {
                collect_loose_ref_names_only(&entry.path(), &full, out, budget);
            } else {
                out.insert(full);
            }
        }
    }
}

fn read_loose_symref(git_dir: &Path, ref_name: &str) -> Option<String> {
    let loose_path = git_dir.join(ref_name.replace('/', "\\"));
    let content = fs::read_to_string(loose_path).ok()?;
    let trimmed = content.trim();
    trimmed.strip_prefix("ref:").map(|t| t.trim().to_string())
}

fn resolve_ref_lazy(
    git_dir: &Path,
    ref_name: &str,
    packed_refs: &HashMap<String, String>,
    depth: usize,
) -> Option<String> {
    if depth > 10 {
        return None;
    }
    // Loose ref always overrides packed-refs.
    let loose_path = git_dir.join(ref_name.replace('/', "\\"));
    if let Ok(content) = fs::read_to_string(&loose_path) {
        let trimmed = content.trim();
        if let Some(target) = trimmed.strip_prefix("ref:") {
            return resolve_ref_lazy(git_dir, target.trim(), packed_refs, depth + 1);
        }
        if is_hex_sha(trimmed) {
            return Some(trimmed.to_ascii_lowercase());
        }
    }
    packed_refs.get(ref_name).cloned()
}

fn check_origin_branch_exists(git_dir: &Path, branch: &str, packed_refs: &HashMap<String, String>) -> bool {
    let full = format!("refs/remotes/origin/{branch}");
    if packed_refs.contains_key(&full) {
        return true;
    }
    git_dir.join(full.replace('/', "\\")).is_file()
}

fn parse_git_config(config_path: &Path) -> (String, Option<bool>, bool) {
    let Ok(text) = fs::read_to_string(config_path) else {
        return (String::new(), None, false);
    };

    let mut current_section = String::new();
    let mut current_subsection = String::new();
    let mut origin_url = String::new();
    let mut autocrlf: Option<bool> = None;
    let mut has_include = false;

    for raw_line in text.lines() {
        let line = raw_line.trim();
        if line.is_empty() || line.starts_with('#') || line.starts_with(';') {
            continue;
        }
        if line.starts_with('[') && line.ends_with(']') {
            let inner = &line[1..line.len() - 1].trim();
            if let Some(space_idx) = inner.find(|c: char| c.is_whitespace()) {
                current_section = inner[..space_idx].to_ascii_lowercase();
                let sub = inner[space_idx..].trim();
                current_subsection = sub.trim_matches('"').to_string();
            } else {
                current_section = inner.to_ascii_lowercase();
                current_subsection.clear();
            }
            if current_section == "include" || current_section == "includeif" {
                has_include = true;
            }
            continue;
        }

        if let Some((k, v)) = line.split_once('=') {
            let key = k.trim().to_ascii_lowercase();
            let val = strip_config_comment(v.trim()).trim_matches('"').to_string();
            if current_section == "remote" && current_subsection == "origin" && key == "url" {
                origin_url = val;
            } else if current_section == "core" && current_subsection.is_empty() && key == "autocrlf" {
                autocrlf = Some(val.eq_ignore_ascii_case("true") || val.eq_ignore_ascii_case("input"));
            }
        }
    }

    (origin_url, autocrlf, has_include)
}

fn read_global_autocrlf() -> bool {
    if let Ok(profile) = std::env::var("USERPROFILE") {
        let (_, ac, _) = parse_git_config(&PathBuf::from(profile).join(".gitconfig"));
        if let Some(v) = ac {
            return v;
        }
    }
    true // Git for Windows default
}

fn strip_config_comment(val: &str) -> &str {
    let mut in_quotes = false;
    let mut escaped = false;
    for (idx, ch) in val.char_indices() {
        if escaped {
            escaped = false;
            continue;
        }
        if ch == '\\' {
            escaped = true;
            continue;
        }
        if ch == '"' {
            in_quotes = !in_quotes;
            continue;
        }
        if !in_quotes && (ch == '#' || ch == ';') {
            return val[..idx].trim_end();
        }
    }
    val
}

fn resolve_worktree_gitdir(admin_dir: &Path, raw: &str) -> String {
    let is_abs = raw.starts_with('/')
        || raw.starts_with('\\')
        || (raw.len() >= 2 && raw.as_bytes()[1] == b':');
    if is_abs {
        normalize_win_path(raw)
    } else {
        let joined = admin_dir.join(raw);
        normalize_win_path(&joined.to_string_lossy())
    }
}

fn strip_trailing_dot_git(path: &str) -> String {
    let norm = normalize_win_path(path);
    if norm.len() > 5 && norm[norm.len() - 5..].eq_ignore_ascii_case("\\.git") {
        norm[..norm.len() - 5].to_string()
    } else {
        norm
    }
}

pub fn normalize_win_path(path: &str) -> String {
    let replaced = path.trim().replace('/', "\\");
    let mut parts: Vec<&str> = Vec::new();
    let prefix_unc = replaced.starts_with("\\\\");
    for seg in replaced.split('\\') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            if parts.len() > 1 || (parts.len() == 1 && !parts[0].ends_with(':')) {
                parts.pop();
            }
        } else {
            parts.push(seg);
        }
    }
    let mut res = if prefix_unc {
        format!("\\\\{}", parts.join("\\"))
    } else {
        parts.join("\\")
    };
    while res.len() > 3 && res.ends_with('\\') {
        res.pop();
    }
    res
}

fn is_hex_sha(s: &str) -> bool {
    (s.len() == 40 || s.len() == 64) && s.bytes().all(|b| b.is_ascii_hexdigit())
}

// ============================================================================
// Batch Directory Sizing (shared Rust work-stealing pool across N directories)
// ============================================================================

struct BatchWalkJob {
    target_idx: usize,
    path_no_nul: Vec<u16>,
}

struct BatchWalkQueue {
    items: Mutex<VecDeque<BatchWalkJob>>,
    cv: Condvar,
    active: AtomicUsize,
    closed: AtomicBool,
}

impl BatchWalkQueue {
    fn new() -> Self {
        Self {
            items: Mutex::new(VecDeque::with_capacity(4096)),
            cv: Condvar::new(),
            active: AtomicUsize::new(0),
            closed: AtomicBool::new(false),
        }
    }

    fn push_one(&self, job: BatchWalkJob) {
        self.active.fetch_add(1, Ordering::AcqRel);
        let mut guard = self.items.lock().unwrap();
        guard.push_back(job);
        self.cv.notify_one();
    }

    fn push_batch(&self, mut jobs: Vec<BatchWalkJob>) {
        if jobs.is_empty() {
            return;
        }
        self.active.fetch_add(jobs.len(), Ordering::AcqRel);
        let mut guard = self.items.lock().unwrap();
        for job in jobs.drain(..) {
            guard.push_back(job);
        }
        self.cv.notify_all();
    }

    fn pop(&self, cancel: &AtomicBool) -> Option<BatchWalkJob> {
        let mut guard = self.items.lock().unwrap();
        loop {
            if cancel.load(Ordering::Relaxed) {
                return None;
            }
            if let Some(job) = guard.pop_back() {
                return Some(job);
            }
            if self.closed.load(Ordering::Acquire) || self.active.load(Ordering::Acquire) == 0 {
                self.closed.store(true, Ordering::Release);
                self.cv.notify_all();
                return None;
            }
            guard = self.cv.wait(guard).unwrap();
        }
    }

    fn is_low(&self, threshold: usize) -> bool {
        let guard = self.items.lock().unwrap();
        guard.len() < threshold
    }

    fn complete_one(&self) {
        if self.active.fetch_sub(1, Ordering::AcqRel) == 1 {
            let _guard = self.items.lock().unwrap();
            self.closed.store(true, Ordering::Release);
            self.cv.notify_all();
        }
    }
}

struct TargetCounters {
    bytes: AtomicU64,
    files: AtomicU64,
    dirs: AtomicU64,
    hash: AtomicU64,
    incomplete: AtomicU32,
    pending: AtomicUsize,
}

impl TargetCounters {
    fn new() -> Self {
        Self {
            bytes: AtomicU64::new(0),
            files: AtomicU64::new(0),
            dirs: AtomicU64::new(0),
            hash: AtomicU64::new(0),
            incomplete: AtomicU32::new(0),
            pending: AtomicUsize::new(0),
        }
    }
}

#[inline]
fn fnv1a_step(mut h: u64, val: u64) -> u64 {
    const FNV_PRIME: u64 = 0x0000_0100_0000_01B3;
    h ^= val;
    h.wrapping_mul(FNV_PRIME)
}

#[inline]
fn filetime_to_u64(ft: &FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

/// Measures `count` directories in ONE shared work-stealing Rust thread pool.
pub fn fast_measure_dirs_batch(
    paths_utf16: &[u16],
    offsets: &[u32],
    worker_count: usize,
    cancel_flag: Option<&AtomicBool>,
    results_out: &mut [FastBatchMeasureItem],
    progress_cb: Option<BatchMeasureProgressCb>,
    user_data: *mut c_void,
) {
    let count = results_out.len();
    if count == 0 || offsets.len() < count + 1 {
        return;
    }

    let counters: Arc<Vec<TargetCounters>> = Arc::new((0..count).map(|_| TargetCounters::new()).collect());
    let queue = Arc::new(BatchWalkQueue::new());
    let local_cancel = Arc::new(AtomicBool::new(false));
    let mut initial_jobs = Vec::with_capacity(count);

    for i in 0..count {
        let start = offsets[i] as usize;
        let end = offsets[i + 1] as usize;
        if end <= start || end > paths_utf16.len() {
            results_out[i] = FastBatchMeasureItem::default();
            if let Some(cb) = progress_cb {
                cb(i as u32, 0, user_data);
            }
            continue;
        }

        let root_nul = to_extended_wide(&paths_utf16[start..end]);
        let attrs = unsafe { GetFileAttributesW(root_nul.as_ptr()) };
        if attrs == u32::MAX
            || (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0
            || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
        {
            results_out[i] = FastBatchMeasureItem::default();
            if let Some(cb) = progress_cb {
                cb(i as u32, 0, user_data);
            }
            continue;
        }

        counters[i].dirs.store(1, Ordering::Relaxed);
        counters[i].pending.store(1, Ordering::Relaxed);
        initial_jobs.push(BatchWalkJob {
            target_idx: i,
            path_no_nul: root_nul[..root_nul.len() - 1].to_vec(),
        });
    }

    if initial_jobs.is_empty() {
        return;
    }

    queue.push_batch(initial_jobs);

    let workers = if worker_count == 0 {
        let cores = thread::available_parallelism().map(|n| n.get()).unwrap_or(8);
        cores.clamp(8, 24)
    } else {
        worker_count.clamp(1, 32)
    };

    let cb_ptr = progress_cb.map(|f| f as usize).unwrap_or(0);
    let user_data_usize = user_data as usize;
    let ext_cancel_ptr = cancel_flag.map(|c| c as *const AtomicBool as usize).unwrap_or(0);

    let mut handles = Vec::with_capacity(workers);
    for _ in 0..workers {
        let queue = Arc::clone(&queue);
        let counters = Arc::clone(&counters);
        let cancel = Arc::clone(&local_cancel);

        handles.push(thread::spawn(move || {
            let mut pattern = Vec::with_capacity(512);
            let mut local_stack: Vec<BatchWalkJob> = Vec::with_capacity(128);
            let mut offload: Vec<BatchWalkJob> = Vec::with_capacity(64);
            let mut find_data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };

            let is_canceled = || -> bool {
                if cancel.load(Ordering::Relaxed) {
                    return true;
                }
                if ext_cancel_ptr != 0 {
                    let ext = unsafe { &*(ext_cancel_ptr as *const AtomicBool) };
                    if ext.load(Ordering::Relaxed) {
                        cancel.store(true, Ordering::Relaxed);
                        return true;
                    }
                }
                false
            };

            while let Some(seed) = queue.pop(&cancel) {
                local_stack.push(seed);

                while let Some(job) = local_stack.pop() {
                    let t_idx = job.target_idx;
                    let tc = &counters[t_idx];

                    if is_canceled() {
                        local_stack.clear();
                        break;
                    }

                    pattern.clear();
                    pattern.extend_from_slice(&job.path_no_nul);
                    if !pattern.ends_with(&[b'\\' as u16]) {
                        pattern.push(b'\\' as u16);
                    }
                    pattern.push(b'*' as u16);
                    pattern.push(0);

                    let find_handle = unsafe {
                        FindFirstFileExW(
                            pattern.as_ptr(),
                            FIND_EX_INFO_BASIC,
                            &mut find_data,
                            FIND_EX_SEARCH_NAME_MATCH,
                            std::ptr::null_mut(),
                            FIND_FIRST_EX_LARGE_FETCH,
                        )
                    };

                    let mut lb = 0u64;
                    let mut lf = 0u64;
                    let mut ld = 0u64;
                    let mut lh = 0u64;
                    let mut child_dirs: Vec<Vec<u16>> = Vec::new();

                    if find_handle == INVALID_HANDLE_VALUE {
                        let err = unsafe { GetLastError() };
                        if err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES {
                            tc.incomplete.store(1, Ordering::Relaxed);
                        }
                    } else {
                        loop {
                            if is_canceled() {
                                break;
                            }
                            let name = wide_name_slice(&find_data.cFileName);
                            if !is_dot_or_dotdot(name) {
                                let attrs = find_data.dwFileAttributes;
                                if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                                    if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0 {
                                        ld += 1;
                                        let mut full = Vec::with_capacity(job.path_no_nul.len() + name.len() + 2);
                                        full.extend_from_slice(&job.path_no_nul);
                                        if !full.ends_with(&[b'\\' as u16]) {
                                            full.push(b'\\' as u16);
                                        }
                                        full.extend_from_slice(name);
                                        child_dirs.push(full);
                                    }
                                } else {
                                    let size = ((find_data.nFileSizeHigh as u64) << 32)
                                        | (find_data.nFileSizeLow as u64);
                                    let mtime = filetime_to_u64(&find_data.ftLastWriteTime);
                                    lb = lb.saturating_add(size);
                                    lf += 1;
                                    lh ^= fnv1a_step(fnv1a_step(0xCBF2_9CE4_8422_2325u64, size), mtime);
                                }
                            }

                            if unsafe { FindNextFileW(find_handle, &mut find_data) } == 0 {
                                break;
                            }
                        }
                        unsafe { FindClose(find_handle) };
                    }

                    if lb > 0 {
                        tc.bytes.fetch_add(lb, Ordering::Relaxed);
                    }
                    if lf > 0 {
                        tc.files.fetch_add(lf, Ordering::Relaxed);
                    }
                    if ld > 0 {
                        tc.dirs.fetch_add(ld, Ordering::Relaxed);
                    }
                    if lh != 0 {
                        tc.hash.fetch_xor(lh, Ordering::Relaxed);
                    }

                    if !child_dirs.is_empty() && !is_canceled() {
                        tc.pending.fetch_add(child_dirs.len(), Ordering::AcqRel);
                        for d in child_dirs {
                            local_stack.push(BatchWalkJob {
                                target_idx: t_idx,
                                path_no_nul: d,
                            });
                        }

                        if local_stack.len() >= 4 && queue.is_low(workers * 2) {
                            let share_count = local_stack.len() / 2;
                            offload.clear();
                            for _ in 0..share_count {
                                if let Some(j) = local_stack.pop() {
                                    offload.push(j);
                                }
                            }
                            if !offload.is_empty() {
                                queue.push_batch(std::mem::take(&mut offload));
                            }
                        }
                    }

                    if tc.pending.fetch_sub(1, Ordering::AcqRel) == 1 && cb_ptr != 0 && !is_canceled() {
                        let cb: BatchMeasureProgressCb = unsafe { std::mem::transmute(cb_ptr) };
                        let total = tc.bytes.load(Ordering::Acquire);
                        cb(t_idx as u32, total, user_data_usize as *mut c_void);
                    }
                }

                queue.complete_one();
            }
        }));
    }

    for h in handles {
        let _ = h.join();
    }

    for i in 0..count {
        results_out[i] = FastBatchMeasureItem {
            total_bytes: counters[i].bytes.load(Ordering::Relaxed),
            total_files: counters[i].files.load(Ordering::Relaxed),
            total_dirs: counters[i].dirs.load(Ordering::Relaxed),
            content_hash: counters[i].hash.load(Ordering::Relaxed),
            incomplete: counters[i].incomplete.load(Ordering::Relaxed),
            _pad: 0,
        };
    }
}

// ============================================================================
// Pure-Rust Git Status + Combined Directory Sizing Engine (100% accuracy gate)
// ============================================================================

/// Pure-Rust SHA-1 implementation (RFC 3174) - zero external dependencies.
struct Sha1 {
    state: [u32; 5],
    buf: [u8; 64],
    buf_len: usize,
    total_len: u64,
}

impl Sha1 {
    fn new() -> Self {
        Self {
            state: [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0],
            buf: [0u8; 64],
            buf_len: 0,
            total_len: 0,
        }
    }

    fn update(&mut self, mut data: &[u8]) {
        self.total_len += data.len() as u64;
        if self.buf_len > 0 {
            let need = 64 - self.buf_len;
            if data.len() < need {
                self.buf[self.buf_len..self.buf_len + data.len()].copy_from_slice(data);
                self.buf_len += data.len();
                return;
            }
            self.buf[self.buf_len..64].copy_from_slice(&data[..need]);
            let block = self.buf;
            self.compress(&block);
            self.buf_len = 0;
            data = &data[need..];
        }
        while data.len() >= 64 {
            let block: [u8; 64] = data[..64].try_into().unwrap();
            self.compress(&block);
            data = &data[64..];
        }
        if !data.is_empty() {
            self.buf[..data.len()].copy_from_slice(data);
            self.buf_len = data.len();
        }
    }

    fn finalize(mut self) -> [u8; 20] {
        let bit_len = self.total_len * 8;
        self.update(&[0x80]);
        if self.buf_len > 56 {
            let pad = [0u8; 64];
            let rem = 64 - self.buf_len;
            self.update(&pad[..rem]);
        }
        let pad = [0u8; 56];
        let rem = 56 - self.buf_len;
        if rem > 0 {
            self.update(&pad[..rem]);
        }
        self.update(&bit_len.to_be_bytes());
        let mut out = [0u8; 20];
        for (i, w) in self.state.iter().enumerate() {
            out[i * 4..(i + 1) * 4].copy_from_slice(&w.to_be_bytes());
        }
        out
    }

    #[inline]
    fn compress(&mut self, block: &[u8; 64]) {
        let mut w = [0u32; 80];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                block[i * 4],
                block[i * 4 + 1],
                block[i * 4 + 2],
                block[i * 4 + 3],
            ]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let [mut a, mut b, mut c, mut d, mut e] = self.state;
        for (i, &wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | ((!b) & d), 0x5A827999u32),
                20..=39 => (b ^ c ^ d, 0x6ED9EBA1u32),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1BBCDCu32),
                _ => (b ^ c ^ d, 0xCA62C1D6u32),
            };
            let temp = a
                .rotate_left(5)
                .wrapping_add(f)
                .wrapping_add(e)
                .wrapping_add(k)
                .wrapping_add(wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = temp;
        }
        self.state[0] = self.state[0].wrapping_add(a);
        self.state[1] = self.state[1].wrapping_add(b);
        self.state[2] = self.state[2].wrapping_add(c);
        self.state[3] = self.state[3].wrapping_add(d);
        self.state[4] = self.state[4].wrapping_add(e);
    }
}

fn git_blob_sha1(data: &[u8]) -> [u8; 20] {
    let mut s = Sha1::new();
    let header = format!("blob {}\0", data.len());
    s.update(header.as_bytes());
    s.update(data);
    s.finalize()
}

fn is_binary_buffer(data: &[u8]) -> bool {
    let check_len = data.len().min(8000);
    data[..check_len].contains(&0)
}

#[cfg(test)]
fn strip_crlf_to_lf(data: &[u8]) -> Option<Vec<u8>> {
    if !data.windows(2).any(|w| w == b"\r\n") {
        return None;
    }
    let mut out = Vec::with_capacity(data.len());
    let mut i = 0;
    while i < data.len() {
        if data[i] == b'\r' && i + 1 < data.len() && data[i + 1] == b'\n' {
            out.push(b'\n');
            i += 2;
        } else {
            out.push(data[i]);
            i += 1;
        }
    }
    Some(out)
}

fn decode_hex_oid(hex: &str) -> Option<[u8; 20]> {
    if hex.len() != 40 {
        return None;
    }
    let mut out = [0u8; 20];
    let bytes = hex.as_bytes();
    for i in 0..20 {
        let hi = hex_nibble(bytes[i * 2])?;
        let lo = hex_nibble(bytes[i * 2 + 1])?;
        out[i] = (hi << 4) | lo;
    }
    Some(out)
}

#[inline]
fn hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

struct IndexEntry {
    mtime_sec: u32,
    mtime_nsec: u32,
    file_size: u32,
    oid: [u8; 20],
    skip_check: bool,
    seen: bool,
}

struct ParsedIndex {
    entries: HashMap<String, IndexEntry>,
    tracked_dirs: HashSet<String>,
    root_tree_oid: Option<[u8; 20]>,
    fallback_reason: u32,
}

fn parse_git_index(bytes: &[u8]) -> ParsedIndex {
    let mut res = ParsedIndex {
        entries: HashMap::new(),
        tracked_dirs: HashSet::new(),
        root_tree_oid: None,
        fallback_reason: FALLBACK_NONE,
    };

    if bytes.len() < 32 || &bytes[0..4] != b"DIRC" {
        res.fallback_reason = FALLBACK_INDEX_PARSE;
        return res;
    }

    let version = u32::from_be_bytes(bytes[4..8].try_into().unwrap());
    let entry_count = u32::from_be_bytes(bytes[8..12].try_into().unwrap()) as usize;
    if version < 2 || version > 4 {
        res.fallback_reason = FALLBACK_INDEX_PARSE;
        return res;
    }

    let data_end = bytes.len().saturating_sub(20);
    let mut pos = 12usize;
    let mut prev_path = String::new();

    res.entries.reserve(entry_count);
    res.tracked_dirs.insert(String::new());

    for _ in 0..entry_count {
        let entry_start = pos;
        if pos + 62 > data_end {
            res.fallback_reason = FALLBACK_INDEX_PARSE;
            return res;
        }
        let mtime_sec = u32::from_be_bytes(bytes[pos + 8..pos + 12].try_into().unwrap());
        let mtime_nsec = u32::from_be_bytes(bytes[pos + 12..pos + 16].try_into().unwrap());
        let mode = u32::from_be_bytes(bytes[pos + 24..pos + 28].try_into().unwrap());
        let file_size = u32::from_be_bytes(bytes[pos + 36..pos + 40].try_into().unwrap());
        let mut oid = [0u8; 20];
        oid.copy_from_slice(&bytes[pos + 40..pos + 60]);
        let flags = u16::from_be_bytes(bytes[pos + 60..pos + 62].try_into().unwrap());
        pos += 62;

        let assume_valid = (flags & 0x8000) != 0;
        let extended = (flags & 0x4000) != 0;
        let stage = (flags >> 12) & 0x3;
        if stage != 0 {
            res.fallback_reason = FALLBACK_SPECIAL_INDEX_ENTRY;
            return res;
        }

        let mut skip_worktree = false;
        if version >= 3 && extended {
            if pos + 2 > data_end {
                res.fallback_reason = FALLBACK_INDEX_PARSE;
                return res;
            }
            let ext_flags = u16::from_be_bytes(bytes[pos..pos + 2].try_into().unwrap());
            pos += 2;
            skip_worktree = (ext_flags & 0x4000) != 0;
            let intent_to_add = (ext_flags & 0x2000) != 0;
            if intent_to_add {
                res.fallback_reason = FALLBACK_SPECIAL_INDEX_ENTRY;
                return res;
            }
        }

        // Submodule (0160000) or symlink (0120000) -> let git.exe handle accurately.
        let file_type = mode & 0o170000;
        if file_type == 0o160000 {
            res.fallback_reason = FALLBACK_SUBMODULE;
            return res;
        }
        if file_type == 0o120000 {
            res.fallback_reason = FALLBACK_SPECIAL_INDEX_ENTRY;
            return res;
        }

        let path_str = if version == 4 {
            let Some((strip_len, next_pos)) = decode_git_varint(bytes, pos, data_end) else {
                res.fallback_reason = FALLBACK_INDEX_PARSE;
                return res;
            };
            pos = next_pos;
            let Some(nul_rel) = bytes[pos..data_end].iter().position(|&b| b == 0) else {
                res.fallback_reason = FALLBACK_INDEX_PARSE;
                return res;
            };
            let suffix = std::str::from_utf8(&bytes[pos..pos + nul_rel]).unwrap_or("");
            pos += nul_rel + 1;
            let keep = prev_path.len().saturating_sub(strip_len);
            let mut full = String::with_capacity(keep + suffix.len());
            full.push_str(&prev_path[..keep]);
            full.push_str(suffix);
            prev_path = full.clone();
            full
        } else {
            let Some(nul_rel) = bytes[pos..data_end].iter().position(|&b| b == 0) else {
                res.fallback_reason = FALLBACK_INDEX_PARSE;
                return res;
            };
            let s = String::from_utf8_lossy(&bytes[pos..pos + nul_rel]).into_owned();
            let entry_len = (pos - entry_start) + nul_rel;
            let padded_len = (entry_len + 8) & !7;
            pos = entry_start + padded_len;
            s
        };

        let lower = path_str.to_ascii_lowercase();
        // Record every ancestor directory prefix in tracked_dirs.
        let mut slash_pos = 0;
        while let Some(rel_idx) = lower[slash_pos..].find('/') {
            let dir_end = slash_pos + rel_idx;
            res.tracked_dirs.insert(lower[..dir_end].to_string());
            slash_pos = dir_end + 1;
        }

        res.entries.insert(
            lower,
            IndexEntry {
                mtime_sec,
                mtime_nsec,
                file_size,
                oid,
                skip_check: assume_valid || skip_worktree,
                seen: false,
            },
        );
    }

    // Parse index extensions until trailing checksum.
    while pos + 8 <= data_end {
        let sig = &bytes[pos..pos + 4];
        let ext_size = u32::from_be_bytes(bytes[pos + 4..pos + 8].try_into().unwrap()) as usize;
        pos += 8;
        if pos + ext_size > data_end {
            break;
        }
        let ext_data = &bytes[pos..pos + ext_size];
        if sig == b"link" {
            // Split index: defer to git.exe.
            res.fallback_reason = FALLBACK_INDEX_PARSE;
            return res;
        }
        if sig == b"TREE" {
            res.root_tree_oid = parse_cache_tree_root(ext_data);
        }
        pos += ext_size;
    }

    res
}

fn decode_git_varint(bytes: &[u8], mut pos: usize, end: usize) -> Option<(usize, usize)> {
    if pos >= end {
        return None;
    }
    let mut b = bytes[pos];
    pos += 1;
    let mut val = (b & 0x7F) as usize;
    while (b & 0x80) != 0 {
        if pos >= end {
            return None;
        }
        b = bytes[pos];
        pos += 1;
        val = ((val + 1) << 7) | ((b & 0x7F) as usize);
    }
    Some((val, pos))
}

fn parse_cache_tree_root(data: &[u8]) -> Option<[u8; 20]> {
    let nul = data.iter().position(|&b| b == 0)?;
    if nul != 0 {
        return None; // root cache-tree entry has empty path ""
    }
    let nl = data[1..].iter().position(|&b| b == b'\n')? + 1;
    let header = std::str::from_utf8(&data[1..nl]).ok()?;
    let (entry_count_str, _) = header.split_once(' ')?;
    let entry_count: i64 = entry_count_str.parse().ok()?;
    if entry_count < 0 {
        return None; // invalidated cache-tree
    }
    let oid_start = nl + 1;
    if oid_start + 20 > data.len() {
        return None;
    }
    let mut oid = [0u8; 20];
    oid.copy_from_slice(&data[oid_start..oid_start + 20]);
    Some(oid)
}

// ============================================================================
// Gitignore Matcher (exact git rules, case-insensitive on Windows)
// ============================================================================

#[derive(Clone)]
struct IgnoreRule {
    base_dir: String,        // lowercase forward-slash, "" for root/global
    pattern: String,         // lowercase forward-slash, leading/trailing / stripped
    segments: Vec<String>,   // pre-split pattern segments for zero-alloc anchored matching
    is_literal: bool,        // true when pattern contains no glob metacharacters
    negated: bool,
    dir_only: bool,
    anchored: bool,
}

fn parse_gitignore_lines(content: &str, base_dir: &str, out: &mut Vec<IgnoreRule>) {
    for raw in content.lines() {
        let mut line = raw.trim_end_matches('\r');
        // Strip trailing unescaped spaces.
        while line.ends_with(' ') && !line.ends_with("\\ ") {
            line = &line[..line.len() - 1];
        }
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut negated = false;
        if let Some(rest) = line.strip_prefix('!') {
            negated = true;
            line = rest;
        }
        // Unescape leading \# or \!
        if line.starts_with("\\#") || line.starts_with("\\!") {
            line = &line[1..];
        }
        if line.is_empty() {
            continue;
        }
        let mut dir_only = false;
        if let Some(rest) = line.strip_suffix('/') {
            dir_only = true;
            line = rest;
        }
        if line.is_empty() {
            continue;
        }
        let anchored = line.contains('/');
        let pattern = line.strip_prefix('/').unwrap_or(line).replace("\\ ", " ").to_ascii_lowercase();
        let is_literal = !pattern.bytes().any(|b| matches!(b, b'*' | b'?' | b'[' | b'\\'));
        let segments = if anchored && !is_literal {
            pattern.split('/').map(|s| s.to_string()).collect()
        } else {
            Vec::new()
        };
        out.push(IgnoreRule {
            base_dir: base_dir.to_string(),
            pattern,
            segments,
            is_literal,
            negated,
            dir_only,
            anchored,
        });
    }
}

#[cfg(test)]
fn is_path_ignored(rel_lower: &str, is_dir: bool, rules: &[IgnoreRule]) -> bool {
    let basename = rel_lower.rsplit('/').next().unwrap_or(rel_lower);

    // Reverse scan: last matching rule wins, so the first match from the end is the final verdict!
    for rule in rules.iter().rev() {
        if rule_matches(rule, rel_lower, basename, is_dir) {
            return !rule.negated;
        }
    }
    false
}

#[inline]
fn rule_matches(rule: &IgnoreRule, rel_lower: &str, basename: &str, is_dir: bool) -> bool {
    if rule.dir_only && !is_dir {
        return false;
    }

    let sub_path = if rule.base_dir.is_empty() {
        rel_lower
    } else if let Some(rest) = rel_lower.strip_prefix(&rule.base_dir) {
        if let Some(after_slash) = rest.strip_prefix('/') {
            after_slash
        } else {
            return false;
        }
    } else {
        return false;
    };

    if rule.anchored {
        if rule.is_literal {
            sub_path == rule.pattern
        } else {
            glob_match_path_presplit(&rule.segments, sub_path)
        }
    } else if rule.is_literal {
        basename == rule.pattern
    } else {
        glob_match_segment(&rule.pattern, basename)
    }
}

enum IgnoreRollbackKind {
    Literal(String),
    Ext(String),
}

/// O(1) indexed wrapper over `Vec<IgnoreRule>` preserving exact git last-match-wins semantics,
/// including negated rules, dir-only rules, anchored globs, and nested `.gitignore` push/pop.
struct IgnoreMatcher {
    rules: Vec<IgnoreRule>,
    slow_indices: Vec<usize>,
    negated_indices: Vec<usize>,
    literal_hits: HashMap<String, Vec<(usize, bool)>>,
    ext_hits: HashMap<String, Vec<(usize, bool)>>,
    rollback_keys: Vec<(usize, IgnoreRollbackKind)>,
}

impl IgnoreMatcher {
    fn new() -> Self {
        Self {
            rules: Vec::with_capacity(128),
            slow_indices: Vec::with_capacity(32),
            negated_indices: Vec::with_capacity(16),
            literal_hits: HashMap::with_capacity(64),
            ext_hits: HashMap::with_capacity(32),
            rollback_keys: Vec::with_capacity(96),
        }
    }

    #[inline]
    fn len(&self) -> usize {
        self.rules.len()
    }

    fn extend_from_slice(&mut self, rules: &[IgnoreRule]) {
        for r in rules {
            self.push_rule(r.clone());
        }
    }

    fn parse_lines(&mut self, content: &str, base_dir: &str) {
        let mut parsed = Vec::new();
        parse_gitignore_lines(content, base_dir, &mut parsed);
        for r in parsed {
            self.push_rule(r);
        }
    }

    fn push_rule(&mut self, rule: IgnoreRule) {
        let idx = self.rules.len();
        if rule.negated {
            self.negated_indices.push(idx);
        }
        if !rule.negated && !rule.anchored && rule.base_dir.is_empty() {
            if rule.is_literal {
                let key = rule.pattern.clone();
                self.literal_hits.entry(key.clone()).or_default().push((idx, rule.dir_only));
                self.rollback_keys.push((idx, IgnoreRollbackKind::Literal(key)));
                self.rules.push(rule);
                return;
            }
            if let Some(ext) = rule.pattern.strip_prefix("*.") {
                if !ext.is_empty() && !ext.bytes().any(|b| matches!(b, b'*' | b'?' | b'[' | b'\\' | b'.')) {
                    let key = ext.to_string();
                    self.ext_hits.entry(key.clone()).or_default().push((idx, rule.dir_only));
                    self.rollback_keys.push((idx, IgnoreRollbackKind::Ext(key)));
                    self.rules.push(rule);
                    return;
                }
            }
        }
        self.slow_indices.push(idx);
        self.rules.push(rule);
    }

    fn truncate(&mut self, saved_len: usize) {
        if self.rules.len() <= saved_len {
            return;
        }
        self.rules.truncate(saved_len);
        while self.slow_indices.last().is_some_and(|&i| i >= saved_len) {
            self.slow_indices.pop();
        }
        while self.negated_indices.last().is_some_and(|&i| i >= saved_len) {
            self.negated_indices.pop();
        }
        while self.rollback_keys.last().is_some_and(|(i, _)| *i >= saved_len) {
            if let Some((_, kind)) = self.rollback_keys.pop() {
                match kind {
                    IgnoreRollbackKind::Literal(k) => {
                        if let Some(v) = self.literal_hits.get_mut(&k) {
                            v.pop();
                            if v.is_empty() {
                                self.literal_hits.remove(&k);
                            }
                        }
                    }
                    IgnoreRollbackKind::Ext(k) => {
                        if let Some(v) = self.ext_hits.get_mut(&k) {
                            v.pop();
                            if v.is_empty() {
                                self.ext_hits.remove(&k);
                            }
                        }
                    }
                }
            }
        }
    }

    #[inline]
    fn is_ignored(&self, rel_lower: &str, is_dir: bool) -> bool {
        let basename = rel_lower.rsplit('/').next().unwrap_or(rel_lower);

        let mut best_fast: Option<usize> = None;
        if let Some(entries) = self.literal_hits.get(basename) {
            for &(idx, dir_only) in entries.iter().rev() {
                if !dir_only || is_dir {
                    best_fast = Some(idx);
                    break;
                }
            }
        }
        if let Some((_, ext)) = basename.rsplit_once('.') {
            if let Some(entries) = self.ext_hits.get(ext) {
                for &(idx, dir_only) in entries.iter().rev() {
                    if !dir_only || is_dir {
                        best_fast = Some(match best_fast {
                            Some(prev) => prev.max(idx),
                            None => idx,
                        });
                        break;
                    }
                }
            }
        }

        if let Some(f_idx) = best_fast {
            if self.negated_indices.last().copied().is_none_or(|n_idx| n_idx < f_idx) {
                return true;
            }
        }

        for &idx in self.slow_indices.iter().rev() {
            if best_fast.is_some_and(|f_idx| idx < f_idx) {
                return true;
            }
            let rule = &self.rules[idx];
            if rule_matches(rule, rel_lower, basename, is_dir) {
                return !rule.negated;
            }
        }
        best_fast.is_some()
    }
}

/// Matches pre-split gitignore segments (supporting `**`) against a relative path with zero heap allocations.
fn glob_match_path_presplit(pat_segs: &[String], path: &str) -> bool {
    let mut path_buf: [&str; 64] = [""; 64];
    let mut len = 0usize;
    for seg in path.split('/') {
        if len < path_buf.len() {
            path_buf[len] = seg;
            len += 1;
        } else {
            let owned: Vec<&str> = path.split('/').collect();
            return match_segments(pat_segs, &owned, 0);
        }
    }
    match_segments(pat_segs, &path_buf[..len], 0)
}

fn match_segments(pat: &[String], path: &[&str], depth: usize) -> bool {
    if depth > 64 {
        return false;
    }
    if pat.is_empty() {
        return path.is_empty();
    }
    if pat[0] == "**" {
        // Collapse consecutive ** segments to avoid exponential backtracking.
        let mut next_pat = &pat[1..];
        while !next_pat.is_empty() && next_pat[0] == "**" {
            next_pat = &next_pat[1..];
        }
        if next_pat.is_empty() {
            return true;
        }
        for i in 0..=path.len() {
            if match_segments(next_pat, &path[i..], depth + 1) {
                return true;
            }
        }
        return false;
    }
    if path.is_empty() {
        return false;
    }
    if glob_match_segment(&pat[0], path[0]) {
        match_segments(&pat[1..], &path[1..], depth + 1)
    } else {
        false
    }
}

/// Matches a single path segment glob (`*`, `?`, `[abc]`, `[!abc]`, `[a-z]`).
fn glob_match_segment(pat: &str, text: &str) -> bool {
    let p = pat.as_bytes();
    let t = text.as_bytes();
    glob_match_bytes(p, t)
}

fn glob_match_bytes(p: &[u8], t: &[u8]) -> bool {
    let (mut pi, mut ti) = (0usize, 0usize);
    let (mut star_p, mut star_t) = (None, 0usize);

    while ti < t.len() {
        if pi < p.len() && p[pi] == b'*' {
            star_p = Some(pi);
            star_t = ti;
            pi += 1;
        } else if pi < p.len() && p[pi] == b'?' {
            pi += 1;
            ti += 1;
        } else if pi < p.len() && p[pi] == b'[' {
            if let Some((matched, next_pi)) = match_char_class(p, pi, t[ti]) {
                if matched {
                    pi = next_pi;
                    ti += 1;
                    continue;
                }
            } else if p[pi] == t[ti] {
                pi += 1;
                ti += 1;
                continue;
            }
            if let Some(sp) = star_p {
                pi = sp + 1;
                star_t += 1;
                ti = star_t;
            } else {
                return false;
            }
        } else if pi < p.len() && p[pi] == b'\\' && pi + 1 < p.len() {
            if p[pi + 1] == t[ti] {
                pi += 2;
                ti += 1;
            } else if let Some(sp) = star_p {
                pi = sp + 1;
                star_t += 1;
                ti = star_t;
            } else {
                return false;
            }
        } else if pi < p.len() && p[pi] == t[ti] {
            pi += 1;
            ti += 1;
        } else if let Some(sp) = star_p {
            pi = sp + 1;
            star_t += 1;
            ti = star_t;
        } else {
            return false;
        }
    }

    while pi < p.len() && p[pi] == b'*' {
        pi += 1;
    }
    pi == p.len()
}

fn match_char_class(p: &[u8], start: usize, ch: u8) -> Option<(bool, usize)> {
    let mut i = start + 1;
    if i >= p.len() {
        return None;
    }
    let negate = p[i] == b'!' || p[i] == b'^';
    if negate {
        i += 1;
    }
    let mut matched = false;
    let first_idx = i;
    while i < p.len() {
        if p[i] == b']' && i > first_idx {
            return Some((if negate { !matched } else { matched }, i + 1));
        }
        if i + 2 < p.len() && p[i + 1] == b'-' && p[i + 2] != b']' {
            if ch >= p[i] && ch <= p[i + 2] {
                matched = true;
            }
            i += 3;
        } else {
            if ch == p[i] {
                matched = true;
            }
            i += 1;
        }
    }
    None
}

// ============================================================================
// Combined Batch Worktree Scanner (Sizing + Pure-Rust Git Status in ONE pass)
// ============================================================================

struct ScanTargetInput {
    worktree_path: String,
    repo_git_dir: String,
    index_path: String,
    head_tree_oid: Option<[u8; 20]>,
    measure_size: bool,
    check_status: bool,
    autocrlf: bool,
}

fn filetime_to_unix(ft: &FILETIME) -> (u32, u32) {
    const WINDOWS_TO_UNIX_TICKS: u64 = 116_444_736_000_000_000;
    let ticks = filetime_to_u64(ft);
    if ticks < WINDOWS_TO_UNIX_TICKS {
        return (0, 0);
    }
    let unix_ticks = ticks - WINDOWS_TO_UNIX_TICKS;
    let sec = (unix_ticks / 10_000_000) as u32;
    let nsec = ((unix_ticks % 10_000_000) * 100) as u32;
    (sec, nsec)
}

fn get_file_mtime_unix(path: &Path) -> Option<(u32, u32)> {
    let meta = fs::metadata(path).ok()?;
    let modified = meta.modified().ok()?;
    let dur = modified.duration_since(std::time::UNIX_EPOCH).ok()?;
    Some((dur.as_secs() as u32, dur.subsec_nanos()))
}

#[derive(Clone, Copy, Default)]
struct GitAttrFlags {
    has_custom_filter: bool,
    has_minus_text: bool,
    has_text_eol: bool,
}

impl GitAttrFlags {
    fn merge(&mut self, other: GitAttrFlags) {
        self.has_custom_filter |= other.has_custom_filter;
        self.has_minus_text |= other.has_minus_text;
        self.has_text_eol |= other.has_text_eol;
    }
}

fn parse_gitattributes_file(path: &Path) -> GitAttrFlags {
    let mut flags = GitAttrFlags::default();
    let Ok(text) = fs::read_to_string(path) else {
        return flags;
    };
    for line in text.lines() {
        let t = line.trim();
        if t.is_empty() || t.starts_with('#') {
            continue;
        }
        // Skip first token (pattern) and inspect attribute tokens.
        for tok in t.split_whitespace().skip(1) {
            if tok.starts_with("filter=")
                || tok.starts_with("working-tree-encoding")
                || tok == "ident"
            {
                flags.has_custom_filter = true;
            } else if tok == "-text" || tok == "binary" || tok == "-eol" {
                flags.has_minus_text = true;
            } else if tok == "text" || tok.starts_with("text=") || tok.starts_with("eol=") {
                flags.has_text_eol = true;
            }
        }
    }
    flags
}

struct RepoScanCacheEntry {
    exclude_rules: Vec<IgnoreRule>,
    attr_flags: GitAttrFlags,
}

enum FileCheckResult {
    Clean,
    Modified,
    FallbackFilter,
    IoError,
}

fn strip_crlf_into(data: &[u8], out: &mut Vec<u8>) -> bool {
    if !data.windows(2).any(|w| w == b"\r\n") {
        return false;
    }
    out.clear();
    out.reserve(data.len());
    let mut i = 0;
    while i < data.len() {
        if data[i] == b'\r' && i + 1 < data.len() && data[i + 1] == b'\n' {
            out.push(b'\n');
            i += 2;
        } else {
            out.push(data[i]);
            i += 1;
        }
    }
    true
}

fn verify_file_content(
    full_wide_no_nul: &[u16],
    file_size_hint: u64,
    expected_oid: &[u8; 20],
    autocrlf: bool,
    attrs: GitAttrFlags,
    read_buf: &mut Vec<u8>,
    lf_buf: &mut Vec<u8>,
) -> FileCheckResult {
    let fs_path = PathBuf::from(OsString::from_wide(full_wide_no_nul));

    // Small/normal files (<= 1 MB): single read into reusable buffer (zero per-file heap allocations).
    if file_size_hint <= 1_048_576 {
        let Ok(mut file) = fs::File::open(&fs_path) else {
            return FileCheckResult::IoError;
        };
        read_buf.clear();
        if file.read_to_end(read_buf).is_err() {
            return FileCheckResult::IoError;
        }
        let raw_oid = git_blob_sha1(read_buf);
        if &raw_oid == expected_oid {
            return FileCheckResult::Clean;
        }
        if attrs.has_custom_filter {
            return FileCheckResult::FallbackFilter;
        }
        if !is_binary_buffer(read_buf) && strip_crlf_into(read_buf, lf_buf) {
            if &git_blob_sha1(lf_buf) == expected_oid {
                if attrs.has_minus_text || (!autocrlf && !attrs.has_text_eol) {
                    return FileCheckResult::FallbackFilter;
                }
                return FileCheckResult::Clean;
            }
        }
        return FileCheckResult::Modified;
    }

    // Large files (> 1 MB): stream in 64 KB stack chunks so giant binaries never bloat laptop RAM.
    let Ok(mut file) = fs::File::open(&fs_path) else {
        return FileCheckResult::IoError;
    };
    let actual_len = file.metadata().map(|m| m.len()).unwrap_or(file_size_hint);
    let mut sha = Sha1::new();
    let header = format!("blob {actual_len}\0");
    sha.update(header.as_bytes());

    let mut chunk = [0u8; 65536];
    let mut total_read = 0u64;
    let mut checked_binary = 0usize;
    let mut is_binary = false;
    let mut crlf_count = 0u64;
    let mut prev_was_cr = false;

    loop {
        let n = match file.read(&mut chunk) {
            Ok(0) => break,
            Ok(n) => n,
            Err(_) => return FileCheckResult::IoError,
        };
        let slice = &chunk[..n];
        sha.update(slice);
        total_read += n as u64;

        if checked_binary < 8000 {
            let take = (8000 - checked_binary).min(n);
            if slice[..take].contains(&0) {
                is_binary = true;
            }
            checked_binary += take;
        }
        if !is_binary {
            if prev_was_cr && slice[0] == b'\n' {
                crlf_count += 1;
            }
            for w in slice.windows(2) {
                if w == b"\r\n" {
                    crlf_count += 1;
                }
            }
            prev_was_cr = slice[n - 1] == b'\r';
        }
    }

    if total_read != actual_len {
        return FileCheckResult::IoError;
    }

    let raw_oid = sha.finalize();
    if &raw_oid == expected_oid {
        return FileCheckResult::Clean;
    }
    if attrs.has_custom_filter {
        return FileCheckResult::FallbackFilter;
    }
    if !is_binary && crlf_count > 0 {
        let Ok(mut file2) = fs::File::open(&fs_path) else {
            return FileCheckResult::IoError;
        };
        let lf_len = total_read.saturating_sub(crlf_count);
        let mut sha_lf = Sha1::new();
        let lf_header = format!("blob {lf_len}\0");
        sha_lf.update(lf_header.as_bytes());

        let mut pending_cr = false;
        let mut out_chunk = Vec::with_capacity(65536);
        loop {
            let n = match file2.read(&mut chunk) {
                Ok(0) => break,
                Ok(n) => n,
                Err(_) => return FileCheckResult::IoError,
            };
            out_chunk.clear();
            let slice = &chunk[..n];
            let mut idx = 0usize;
            if pending_cr {
                if slice[0] == b'\n' {
                    out_chunk.push(b'\n');
                    idx = 1;
                } else {
                    out_chunk.push(b'\r');
                }
                pending_cr = false;
            }
            while idx < n {
                if slice[idx] == b'\r' {
                    if idx + 1 < n {
                        if slice[idx + 1] == b'\n' {
                            out_chunk.push(b'\n');
                            idx += 2;
                        } else {
                            out_chunk.push(b'\r');
                            idx += 1;
                        }
                    } else {
                        pending_cr = true;
                        idx += 1;
                    }
                } else {
                    out_chunk.push(slice[idx]);
                    idx += 1;
                }
            }
            if !out_chunk.is_empty() {
                sha_lf.update(&out_chunk);
            }
        }
        if pending_cr {
            sha_lf.update(&[b'\r']);
        }
        if &sha_lf.finalize() == expected_oid {
            if attrs.has_minus_text || (!autocrlf && !attrs.has_text_eol) {
                return FileCheckResult::FallbackFilter;
            }
            return FileCheckResult::Clean;
        }
    }

    FileCheckResult::Modified
}

fn read_global_ignore_rules() -> Vec<IgnoreRule> {
    let mut rules = Vec::new();
    let Ok(profile) = std::env::var("USERPROFILE") else {
        return rules;
    };
    let profile_path = PathBuf::from(&profile);
    // Check core.excludesFile in ~/.gitconfig
    let mut custom_path: Option<PathBuf> = None;
    if let Ok(text) = fs::read_to_string(profile_path.join(".gitconfig")) {
        let mut in_core = false;
        for raw in text.lines() {
            let line = raw.trim();
            if line.starts_with('[') && line.ends_with(']') {
                in_core = line[1..line.len() - 1].trim().eq_ignore_ascii_case("core");
            } else if in_core {
                if let Some((k, v)) = line.split_once('=') {
                    if k.trim().eq_ignore_ascii_case("excludesfile") {
                        let p = strip_config_comment(v.trim()).trim_matches('"').trim();
                        if !p.is_empty() {
                            if let Some(rest) = p.strip_prefix("~/") {
                                custom_path = Some(profile_path.join(rest));
                            } else {
                                custom_path = Some(PathBuf::from(p));
                            }
                        }
                    }
                }
            }
        }
    }

    let ignore_path = custom_path.unwrap_or_else(|| profile_path.join(".config").join("git").join("ignore"));
    if let Ok(content) = fs::read_to_string(ignore_path) {
        parse_gitignore_lines(&content, "", &mut rules);
    }
    rules
}

/// Scans `count` worktrees in ONE shared Rust thread pool, computing exact sizes AND pure-Rust git status.
/// Any worktree with staged changes, submodules, LFS/filter mismatches, or untracked junctions is marked
/// `status_resolved = 0` so C# falls back to `git status --porcelain` ONLY for that worktree.
pub fn fast_scan_worktrees_batch(
    spec_buf: &[u8],
    worker_count: usize,
    cancel_flag: Option<&AtomicBool>,
    results_out: &mut [FastWorktreeScanResult],
    progress_cb: Option<WorktreeScanProgressCb>,
    user_data: *mut c_void,
) {
    let targets = match parse_scan_specs(spec_buf) {
        Some(t) if t.len() == results_out.len() => t,
        _ => return,
    };
    let count = targets.len();
    if count == 0 {
        return;
    }

    let global_ignores = Arc::new(read_global_ignore_rules());

    // Pre-cache per-repo exclude rules and .git/info/attributes ONCE per unique repository.
    let mut repo_cache_map: HashMap<String, RepoScanCacheEntry> = HashMap::new();
    for t in &targets {
        if !t.repo_git_dir.is_empty() && !repo_cache_map.contains_key(&t.repo_git_dir) {
            let repo_git = Path::new(&t.repo_git_dir);
            let mut exclude_rules = Vec::new();
            if let Ok(ex_text) = fs::read_to_string(repo_git.join("info").join("exclude")) {
                parse_gitignore_lines(&ex_text, "", &mut exclude_rules);
            }
            let attr_flags = parse_gitattributes_file(&repo_git.join("info").join("attributes"));
            repo_cache_map.insert(
                t.repo_git_dir.clone(),
                RepoScanCacheEntry {
                    exclude_rules,
                    attr_flags,
                },
            );
        }
    }
    let repo_cache = Arc::new(repo_cache_map);

    let counters: Arc<Vec<TargetCounters>> = Arc::new((0..count).map(|_| TargetCounters::new()).collect());
    let dirty_counts: Arc<Vec<AtomicI32>> = Arc::new((0..count).map(|_| AtomicI32::new(-1)).collect());
    let status_resolved: Arc<Vec<AtomicU32>> = Arc::new((0..count).map(|_| AtomicU32::new(0)).collect());
    let fallback_reasons: Arc<Vec<AtomicU32>> = Arc::new((0..count).map(|_| AtomicU32::new(0)).collect());

    let size_queue = Arc::new(BatchWalkQueue::new());
    let targets_arc = Arc::new(targets);
    let next_target = Arc::new(AtomicUsize::new(0));
    let local_cancel = Arc::new(AtomicBool::new(false));

    let workers = if worker_count == 0 {
        let cores = thread::available_parallelism().map(|n| n.get()).unwrap_or(8);
        cores.clamp(8, 24)
    } else {
        worker_count.clamp(1, 32)
    };

    let cb_ptr = progress_cb.map(|f| f as usize).unwrap_or(0);
    let user_data_usize = user_data as usize;
    let ext_cancel_ptr = cancel_flag.map(|c| c as *const AtomicBool as usize).unwrap_or(0);

    // Phase 1: Parallel worktree status + top-level walk across all workers.
    // Any ignored untracked directory (e.g., node_modules, bin, obj, target) needing size measurement
    // is offloaded to `size_queue` so idle workers work-steal huge directories in parallel!
    for i in 0..count {
        counters[i].pending.store(1, Ordering::Relaxed);
    }

    let mut handles = Vec::with_capacity(workers);
    for _ in 0..workers {
        let targets_arc = Arc::clone(&targets_arc);
        let next_target = Arc::clone(&next_target);
        let global_ignores = Arc::clone(&global_ignores);
        let repo_cache = Arc::clone(&repo_cache);
        let counters = Arc::clone(&counters);
        let dirty_counts = Arc::clone(&dirty_counts);
        let status_resolved = Arc::clone(&status_resolved);
        let fallback_reasons = Arc::clone(&fallback_reasons);
        let size_queue = Arc::clone(&size_queue);
        let cancel = Arc::clone(&local_cancel);

        handles.push(thread::spawn(move || {
            let mut scratch = WorkerScanScratch::new();
            let is_canceled = || -> bool {
                if cancel.load(Ordering::Relaxed) {
                    return true;
                }
                if ext_cancel_ptr != 0 {
                    let ext = unsafe { &*(ext_cancel_ptr as *const AtomicBool) };
                    if ext.load(Ordering::Relaxed) {
                        cancel.store(true, Ordering::Relaxed);
                        return true;
                    }
                }
                false
            };

            loop {
                if is_canceled() {
                    break;
                }
                let idx = next_target.fetch_add(1, Ordering::Relaxed);
                if idx >= targets_arc.len() {
                    break;
                }
                let target = &targets_arc[idx];
                let tc = &counters[idx];

                let (dirty, resolved, reason) = scan_single_worktree(
                    idx,
                    target,
                    &global_ignores,
                    &repo_cache,
                    tc,
                    &size_queue,
                    &mut scratch,
                    &is_canceled,
                );

                dirty_counts[idx].store(dirty, Ordering::Release);
                status_resolved[idx].store(if resolved { 1 } else { 0 }, Ordering::Release);
                fallback_reasons[idx].store(reason, Ordering::Release);

                // Release our primary worktree pending ref; if no offloaded size jobs remain, fire callback now!
                if tc.pending.fetch_sub(1, Ordering::AcqRel) == 1 && cb_ptr != 0 && !is_canceled() {
                    let cb: WorktreeScanProgressCb = unsafe { std::mem::transmute(cb_ptr) };
                    cb(
                        idx as u32,
                        tc.bytes.load(Ordering::Acquire),
                        dirty,
                        if resolved { 1 } else { 0 },
                        user_data_usize as *mut c_void,
                    );
                }
            }
        }));
    }

    for h in handles {
        let _ = h.join();
    }

    // Phase 2: Drain any offloaded ignored-directory sizing jobs in parallel across all workers!
    if size_queue.active.load(Ordering::Acquire) > 0 && !local_cancel.load(Ordering::Relaxed) {
        let mut size_handles = Vec::with_capacity(workers);
        for _ in 0..workers {
            let queue = Arc::clone(&size_queue);
            let counters = Arc::clone(&counters);
            let dirty_counts = Arc::clone(&dirty_counts);
            let status_resolved = Arc::clone(&status_resolved);
            let cancel = Arc::clone(&local_cancel);

            size_handles.push(thread::spawn(move || {
                let mut pattern = Vec::with_capacity(512);
                let mut local_stack: Vec<BatchWalkJob> = Vec::with_capacity(128);
                let mut offload: Vec<BatchWalkJob> = Vec::with_capacity(64);
                let mut find_data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };

                let is_canceled = || -> bool {
                    if cancel.load(Ordering::Relaxed) {
                        return true;
                    }
                    if ext_cancel_ptr != 0 {
                        let ext = unsafe { &*(ext_cancel_ptr as *const AtomicBool) };
                        if ext.load(Ordering::Relaxed) {
                            cancel.store(true, Ordering::Relaxed);
                            return true;
                        }
                    }
                    false
                };

                while let Some(seed) = queue.pop(&cancel) {
                    local_stack.push(seed);

                    while let Some(job) = local_stack.pop() {
                        let t_idx = job.target_idx;
                        let tc = &counters[t_idx];

                        if is_canceled() {
                            local_stack.clear();
                            break;
                        }

                        pattern.clear();
                        pattern.extend_from_slice(&job.path_no_nul);
                        if !pattern.ends_with(&[b'\\' as u16]) {
                            pattern.push(b'\\' as u16);
                        }
                        pattern.push(b'*' as u16);
                        pattern.push(0);

                        let find_handle = unsafe {
                            FindFirstFileExW(
                                pattern.as_ptr(),
                                FIND_EX_INFO_BASIC,
                                &mut find_data,
                                FIND_EX_SEARCH_NAME_MATCH,
                                std::ptr::null_mut(),
                                FIND_FIRST_EX_LARGE_FETCH,
                            )
                        };

                        let mut lb = 0u64;
                        let mut lf = 0u64;
                        let mut ld = 0u64;
                        let mut child_dirs: Vec<Vec<u16>> = Vec::new();

                        if find_handle == INVALID_HANDLE_VALUE {
                            let err = unsafe { GetLastError() };
                            if err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES {
                                tc.incomplete.store(1, Ordering::Relaxed);
                            }
                        } else {
                            loop {
                                if is_canceled() {
                                    break;
                                }
                                let name = wide_name_slice(&find_data.cFileName);
                                if !is_dot_or_dotdot(name) {
                                    let attrs = find_data.dwFileAttributes;
                                    if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                                        if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0 {
                                            ld += 1;
                                            let mut full =
                                                Vec::with_capacity(job.path_no_nul.len() + name.len() + 2);
                                            full.extend_from_slice(&job.path_no_nul);
                                            if !full.ends_with(&[b'\\' as u16]) {
                                                full.push(b'\\' as u16);
                                            }
                                            full.extend_from_slice(name);
                                            child_dirs.push(full);
                                        }
                                    } else {
                                        let size = ((find_data.nFileSizeHigh as u64) << 32)
                                            | (find_data.nFileSizeLow as u64);
                                        lb = lb.saturating_add(size);
                                        lf += 1;
                                    }
                                }
                                if unsafe { FindNextFileW(find_handle, &mut find_data) } == 0 {
                                    break;
                                }
                            }
                            unsafe { FindClose(find_handle) };
                        }

                        if lb > 0 {
                            tc.bytes.fetch_add(lb, Ordering::Relaxed);
                        }
                        if lf > 0 {
                            tc.files.fetch_add(lf, Ordering::Relaxed);
                        }
                        if ld > 0 {
                            tc.dirs.fetch_add(ld, Ordering::Relaxed);
                        }

                        if !child_dirs.is_empty() && !is_canceled() {
                            tc.pending.fetch_add(child_dirs.len(), Ordering::AcqRel);
                            for d in child_dirs {
                                local_stack.push(BatchWalkJob {
                                    target_idx: t_idx,
                                    path_no_nul: d,
                                });
                            }
                            if local_stack.len() >= 4 && queue.is_low(workers * 2) {
                                let share = local_stack.len() / 2;
                                offload.clear();
                                for _ in 0..share {
                                    if let Some(j) = local_stack.pop() {
                                        offload.push(j);
                                    }
                                }
                                if !offload.is_empty() {
                                    queue.push_batch(std::mem::take(&mut offload));
                                }
                            }
                        }

                        if tc.pending.fetch_sub(1, Ordering::AcqRel) == 1 && cb_ptr != 0 && !is_canceled() {
                            let cb: WorktreeScanProgressCb = unsafe { std::mem::transmute(cb_ptr) };
                            cb(
                                t_idx as u32,
                                tc.bytes.load(Ordering::Acquire),
                                dirty_counts[t_idx].load(Ordering::Acquire),
                                status_resolved[t_idx].load(Ordering::Acquire),
                                user_data_usize as *mut c_void,
                            );
                        }
                    }

                    queue.complete_one();
                }
            }));
        }

        for h in size_handles {
            let _ = h.join();
        }
    }

    for i in 0..count {
        results_out[i] = FastWorktreeScanResult {
            total_bytes: counters[i].bytes.load(Ordering::Relaxed),
            total_files: counters[i].files.load(Ordering::Relaxed),
            total_dirs: counters[i].dirs.load(Ordering::Relaxed),
            incomplete: counters[i].incomplete.load(Ordering::Relaxed),
            dirty_count: dirty_counts[i].load(Ordering::Relaxed),
            status_resolved: status_resolved[i].load(Ordering::Relaxed),
            fallback_reason: fallback_reasons[i].load(Ordering::Relaxed),
        };
    }
}

struct WorkerScanScratch {
    pattern_buf: Vec<u16>,
    dir_wide_buf: Vec<u16>,
    rel_buf: String,
    read_buf: Vec<u8>,
    lf_buf: Vec<u8>,
}

impl WorkerScanScratch {
    fn new() -> Self {
        Self {
            pattern_buf: Vec::with_capacity(512),
            dir_wide_buf: Vec::with_capacity(512),
            rel_buf: String::with_capacity(256),
            read_buf: Vec::with_capacity(64 * 1024),
            lf_buf: Vec::with_capacity(64 * 1024),
        }
    }
}

fn scan_single_worktree<F: Fn() -> bool>(
    target_idx: usize,
    target: &ScanTargetInput,
    global_ignores: &[IgnoreRule],
    repo_cache: &HashMap<String, RepoScanCacheEntry>,
    tc: &TargetCounters,
    size_queue: &BatchWalkQueue,
    scratch: &mut WorkerScanScratch,
    is_canceled: &F,
) -> (i32, bool, u32) {
    let wt_utf16: Vec<u16> = target.worktree_path.encode_utf16().collect();
    let root_nul = to_extended_wide(&wt_utf16);
    let attrs = unsafe { GetFileAttributesW(root_nul.as_ptr()) };
    if attrs == u32::MAX
        || (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0
        || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
    {
        return (-1, false, FALLBACK_IO_ERROR);
    }

    let root_no_nul = &root_nul[..root_nul.len() - 1];
    tc.dirs.store(1, Ordering::Relaxed);

    // Try preparing pure-Rust git status if requested.
    let mut index_opt: Option<(ParsedIndex, (u32, u32), GitAttrFlags, IgnoreMatcher)> = None;
    let mut early_fallback_reason = FALLBACK_NONE;

    if target.check_status {
        if let Some(head_tree) = target.head_tree_oid {
            let idx_path = Path::new(&target.index_path);
            if let Ok(idx_bytes) = fs::read(idx_path) {
                let parsed = parse_git_index(&idx_bytes);
                if parsed.fallback_reason != FALLBACK_NONE {
                    early_fallback_reason = parsed.fallback_reason;
                } else if parsed.root_tree_oid != Some(head_tree) {
                    early_fallback_reason = FALLBACK_CACHE_TREE_MISMATCH;
                } else {
                    let idx_mtime = get_file_mtime_unix(idx_path).unwrap_or((0, 0));
                    let mut attr_flags = parse_gitattributes_file(&Path::new(&target.worktree_path).join(".gitattributes"));
                    let mut matcher = IgnoreMatcher::new();
                    matcher.extend_from_slice(global_ignores);
                    if let Some(cached) = repo_cache.get(&target.repo_git_dir) {
                        attr_flags.merge(cached.attr_flags);
                        matcher.extend_from_slice(&cached.exclude_rules);
                    } else if !target.repo_git_dir.is_empty() {
                        let repo_git = Path::new(&target.repo_git_dir);
                        attr_flags.merge(parse_gitattributes_file(&repo_git.join("info").join("attributes")));
                        if let Ok(ex_text) = fs::read_to_string(repo_git.join("info").join("exclude")) {
                            matcher.parse_lines(&ex_text, "");
                        }
                    }
                    index_opt = Some((parsed, idx_mtime, attr_flags, matcher));
                }
            } else {
                early_fallback_reason = FALLBACK_IO_ERROR;
            }
        } else {
            early_fallback_reason = FALLBACK_NO_HEAD_TREE;
        }
    }

    // If we cannot resolve status in Rust, simply offload the root dir to size_queue (if sizing requested).
    let Some((mut index, idx_mtime, attr_flags, mut matcher)) = index_opt else {
        if target.measure_size {
            tc.pending.fetch_add(1, Ordering::AcqRel);
            size_queue.push_one(BatchWalkJob {
                target_idx,
                path_no_nul: root_no_nul.to_vec(),
            });
        }
        return (-1, false, early_fallback_reason);
    };

    scratch.dir_wide_buf.clear();
    scratch.dir_wide_buf.extend_from_slice(root_no_nul);
    scratch.rel_buf.clear();

    let mut state = StatusWalkState {
        target_idx,
        measure_size: target.measure_size,
        autocrlf: target.autocrlf,
        attr_flags,
        idx_mtime,
        index: &mut index,
        tc,
        size_queue,
        modified_count: 0,
        untracked_count: 0,
        fallback_reason: FALLBACK_NONE,
        scratch,
    };

    walk_tracked_dir(&mut state, false, &mut matcher, is_canceled);

    if is_canceled() {
        return (-1, false, FALLBACK_IO_ERROR);
    }

    if state.fallback_reason != FALLBACK_NONE {
        return (-1, false, state.fallback_reason);
    }

    let mut deleted_count = 0i32;
    for entry in state.index.entries.values() {
        if !entry.skip_check && !entry.seen {
            deleted_count += 1;
        }
    }

    let total_dirty = state.modified_count + deleted_count + state.untracked_count;
    (total_dirty, true, FALLBACK_NONE)
}

struct StatusWalkState<'a> {
    target_idx: usize,
    measure_size: bool,
    autocrlf: bool,
    attr_flags: GitAttrFlags,
    idx_mtime: (u32, u32),
    index: &'a mut ParsedIndex,
    tc: &'a TargetCounters,
    size_queue: &'a BatchWalkQueue,
    modified_count: i32,
    untracked_count: i32,
    fallback_reason: u32,
    scratch: &'a mut WorkerScanScratch,
}

struct DirChildEntry {
    wide_start: u32,
    wide_len: u32,
    lower_start: u32,
    lower_len: u32,
    attrs: u32,
    size: u64,
    mtime: (u32, u32),
}

struct DirListing {
    entries: Vec<DirChildEntry>,
    wide_arena: Vec<u16>,
    lower_arena: String,
    gitignore_wide: Option<(u32, u32)>,
}

fn read_dir_children(dir_no_nul: &[u16], pattern_buf: &mut Vec<u16>, tc: &TargetCounters) -> DirListing {
    pattern_buf.clear();
    pattern_buf.extend_from_slice(dir_no_nul);
    if !pattern_buf.ends_with(&[b'\\' as u16]) {
        pattern_buf.push(b'\\' as u16);
    }
    pattern_buf.push(b'*' as u16);
    pattern_buf.push(0);

    let mut listing = DirListing {
        entries: Vec::with_capacity(32),
        wide_arena: Vec::with_capacity(512),
        lower_arena: String::with_capacity(512),
        gitignore_wide: None,
    };

    let mut find_data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };
    let handle = unsafe {
        FindFirstFileExW(
            pattern_buf.as_ptr(),
            FIND_EX_INFO_BASIC,
            &mut find_data,
            FIND_EX_SEARCH_NAME_MATCH,
            std::ptr::null_mut(),
            FIND_FIRST_EX_LARGE_FETCH,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        let err = unsafe { GetLastError() };
        if err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES {
            tc.incomplete.store(1, Ordering::Relaxed);
        }
        return listing;
    }

    loop {
        let name = wide_name_slice(&find_data.cFileName);
        if !is_dot_or_dotdot(name) {
            let wide_start = listing.wide_arena.len() as u32;
            listing.wide_arena.extend_from_slice(name);
            let wide_len = name.len() as u32;

            let lower_start = listing.lower_arena.len() as u32;
            let all_ascii = name.iter().all(|&u| u < 0x80);
            if all_ascii {
                listing.lower_arena.reserve(name.len());
                for &u in name {
                    listing.lower_arena.push((u as u8).to_ascii_lowercase() as char);
                }
            } else {
                for ch_res in std::char::decode_utf16(name.iter().copied()) {
                    let ch = ch_res.unwrap_or('\u{FFFD}');
                    listing.lower_arena.push(ch.to_ascii_lowercase());
                }
            }
            let lower_len = (listing.lower_arena.len() as u32) - lower_start;

            let attrs = find_data.dwFileAttributes;
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0
                && lower_len == 10
                && &listing.lower_arena[lower_start as usize..(lower_start + lower_len) as usize] == ".gitignore"
            {
                listing.gitignore_wide = Some((wide_start, wide_len));
            }

            let size = ((find_data.nFileSizeHigh as u64) << 32) | (find_data.nFileSizeLow as u64);
            let mtime = filetime_to_unix(&find_data.ftLastWriteTime);
            listing.entries.push(DirChildEntry {
                wide_start,
                wide_len,
                lower_start,
                lower_len,
                attrs,
                size,
                mtime,
            });
        }
        if unsafe { FindNextFileW(handle, &mut find_data) } == 0 {
            break;
        }
    }
    unsafe { FindClose(handle) };
    listing
}

#[inline]
fn push_wide_child(buf: &mut Vec<u16>, child: &[u16]) {
    if !buf.ends_with(&[b'\\' as u16]) {
        buf.push(b'\\' as u16);
    }
    buf.extend_from_slice(child);
}

fn walk_tracked_dir<F: Fn() -> bool>(
    state: &mut StatusWalkState<'_>,
    parent_ignored: bool,
    matcher: &mut IgnoreMatcher,
    is_canceled: &F,
) {
    if is_canceled() {
        return;
    }

    let listing = read_dir_children(&state.scratch.dir_wide_buf, &mut state.scratch.pattern_buf, state.tc);
    let saved_rule_len = matcher.len();
    let saved_rel_len = state.scratch.rel_buf.len();
    let saved_wide_len = state.scratch.dir_wide_buf.len();

    // Load .gitignore in this directory before checking children.
    if let Some((gs, gl)) = listing.gitignore_wide {
        push_wide_child(&mut state.scratch.dir_wide_buf, &listing.wide_arena[gs as usize..(gs + gl) as usize]);
        let gi_path = PathBuf::from(OsString::from_wide(&state.scratch.dir_wide_buf));
        state.scratch.dir_wide_buf.truncate(saved_wide_len);
        if let Ok(content) = fs::read_to_string(gi_path) {
            matcher.parse_lines(&content, &state.scratch.rel_buf);
        }
    }

    let mut lb = 0u64;
    let mut lf = 0u64;
    let mut ld = 0u64;

    for child in &listing.entries {
        if is_canceled() {
            break;
        }
        if !state.measure_size && state.fallback_reason != FALLBACK_NONE {
            break;
        }

        let is_dir = (child.attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
        let is_reparse = (child.attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        let name_lower = &listing.lower_arena[child.lower_start as usize..(child.lower_start + child.lower_len) as usize];

        state.scratch.rel_buf.truncate(saved_rel_len);
        if saved_rel_len > 0 {
            state.scratch.rel_buf.push('/');
        }
        state.scratch.rel_buf.push_str(name_lower);

        if !is_dir {
            lb = lb.saturating_add(child.size);
            lf += 1;

            if name_lower == ".git" {
                continue;
            }

            if state.fallback_reason != FALLBACK_NONE {
                continue;
            }

            if let Some(entry) = state.index.entries.get_mut(state.scratch.rel_buf.as_str()) {
                entry.seen = true;
                if !entry.skip_check {
                    let stat_matches = child.mtime.0 == entry.mtime_sec
                        && child.mtime.1 == entry.mtime_nsec
                        && child.size <= u32::MAX as u64
                        && (child.size as u32) == entry.file_size
                        && !(child.mtime.0 == state.idx_mtime.0 && child.mtime.1 == state.idx_mtime.1);

                    if !stat_matches {
                        let name_wide = &listing.wide_arena[child.wide_start as usize..(child.wide_start + child.wide_len) as usize];
                        push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                        let res = verify_file_content(
                            &state.scratch.dir_wide_buf,
                            child.size,
                            &entry.oid,
                            state.autocrlf,
                            state.attr_flags,
                            &mut state.scratch.read_buf,
                            &mut state.scratch.lf_buf,
                        );
                        state.scratch.dir_wide_buf.truncate(saved_wide_len);
                        match res {
                            FileCheckResult::Clean => {}
                            FileCheckResult::Modified => state.modified_count += 1,
                            FileCheckResult::FallbackFilter => state.fallback_reason = FALLBACK_GITATTRIBUTES_FILTER,
                            FileCheckResult::IoError => state.fallback_reason = FALLBACK_IO_ERROR,
                        }
                    }
                }
            } else if !parent_ignored && !matcher.is_ignored(&state.scratch.rel_buf, false) {
                state.untracked_count += 1;
            }
        } else {
            if is_reparse {
                if state.fallback_reason == FALLBACK_NONE {
                    let rel = state.scratch.rel_buf.as_str();
                    if state.index.entries.contains_key(rel)
                        || state.index.tracked_dirs.contains(rel)
                        || (!parent_ignored && !matcher.is_ignored(rel, true))
                    {
                        state.fallback_reason = FALLBACK_UNTRACKED_REPARSE;
                    }
                }
                continue;
            }

            ld += 1;
            let name_wide = &listing.wide_arena[child.wide_start as usize..(child.wide_start + child.wide_len) as usize];

            if name_lower == ".git" {
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
                continue;
            }

            // Typechange: file in index replaced by directory on disk -> fallback to git.
            if state.fallback_reason == FALLBACK_NONE && state.index.entries.contains_key(state.scratch.rel_buf.as_str()) {
                state.fallback_reason = FALLBACK_SPECIAL_INDEX_ENTRY;
            }

            if state.fallback_reason != FALLBACK_NONE {
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
                continue;
            }

            let child_is_tracked = state.index.tracked_dirs.contains(state.scratch.rel_buf.as_str());
            let child_ignored = parent_ignored || matcher.is_ignored(&state.scratch.rel_buf, true);

            if child_is_tracked {
                push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                walk_tracked_dir(state, child_ignored, matcher, is_canceled);
                state.scratch.dir_wide_buf.truncate(saved_wide_len);
            } else if child_ignored {
                // Zero untracked files here; offload directory sizing to parallel pool if requested.
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
            } else {
                // Untracked candidate directory: git status --porcelain prints ONE `?? dir/` line
                // iff it contains at least one non-ignored file (or nested .git).
                push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                let has_untracked = probe_untracked_dir(state, matcher, is_canceled);
                state.scratch.dir_wide_buf.truncate(saved_wide_len);
                if has_untracked && state.fallback_reason == FALLBACK_NONE {
                    state.untracked_count += 1;
                }
            }
        }
    }

    state.scratch.rel_buf.truncate(saved_rel_len);

    if lb > 0 {
        state.tc.bytes.fetch_add(lb, Ordering::Relaxed);
    }
    if lf > 0 {
        state.tc.files.fetch_add(lf, Ordering::Relaxed);
    }
    if ld > 0 {
        state.tc.dirs.fetch_add(ld, Ordering::Relaxed);
    }

    matcher.truncate(saved_rule_len);
}

/// Inspects an untracked, non-ignored directory to check if it contains at least one non-ignored file
/// (or nested `.git`), while simultaneously accounting for bytes/offloading sizing if `measure_size` is set.
fn probe_untracked_dir<F: Fn() -> bool>(
    state: &mut StatusWalkState<'_>,
    matcher: &mut IgnoreMatcher,
    is_canceled: &F,
) -> bool {
    if is_canceled() {
        return false;
    }

    let listing = read_dir_children(&state.scratch.dir_wide_buf, &mut state.scratch.pattern_buf, state.tc);
    let saved_rule_len = matcher.len();
    let saved_rel_len = state.scratch.rel_buf.len();
    let saved_wide_len = state.scratch.dir_wide_buf.len();

    if let Some((gs, gl)) = listing.gitignore_wide {
        push_wide_child(&mut state.scratch.dir_wide_buf, &listing.wide_arena[gs as usize..(gs + gl) as usize]);
        let gi_path = PathBuf::from(OsString::from_wide(&state.scratch.dir_wide_buf));
        state.scratch.dir_wide_buf.truncate(saved_wide_len);
        if let Ok(content) = fs::read_to_string(gi_path) {
            matcher.parse_lines(&content, &state.scratch.rel_buf);
        }
    }

    let mut found_untracked = false;
    let mut lb = 0u64;
    let mut lf = 0u64;
    let mut ld = 0u64;

    for child in &listing.entries {
        if is_canceled() {
            break;
        }
        if !state.measure_size && (found_untracked || state.fallback_reason != FALLBACK_NONE) {
            break;
        }

        let is_dir = (child.attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
        let is_reparse = (child.attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        let name_lower = &listing.lower_arena[child.lower_start as usize..(child.lower_start + child.lower_len) as usize];

        state.scratch.rel_buf.truncate(saved_rel_len);
        if saved_rel_len > 0 {
            state.scratch.rel_buf.push('/');
        }
        state.scratch.rel_buf.push_str(name_lower);

        if !is_dir {
            lb = lb.saturating_add(child.size);
            lf += 1;
            if name_lower == ".git" {
                found_untracked = true;
            } else if !found_untracked && !matcher.is_ignored(&state.scratch.rel_buf, false) {
                found_untracked = true;
            }
        } else {
            if is_reparse {
                if !found_untracked && !matcher.is_ignored(&state.scratch.rel_buf, true) {
                    state.fallback_reason = FALLBACK_UNTRACKED_REPARSE;
                }
                continue;
            }
            ld += 1;
            let name_wide = &listing.wide_arena[child.wide_start as usize..(child.wide_start + child.wide_len) as usize];

            if name_lower == ".git" {
                found_untracked = true;
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
                continue;
            }

            if found_untracked {
                // Already proven this untracked parent dir has non-ignored content!
                // Offload remaining subtree sizing to parallel pool if sizing is enabled.
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
            } else if matcher.is_ignored(&state.scratch.rel_buf, true) {
                if state.measure_size {
                    push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                    let child_wide = state.scratch.dir_wide_buf.clone();
                    state.scratch.dir_wide_buf.truncate(saved_wide_len);
                    state.tc.pending.fetch_add(1, Ordering::AcqRel);
                    state.size_queue.push_one(BatchWalkJob {
                        target_idx: state.target_idx,
                        path_no_nul: child_wide,
                    });
                }
            } else {
                push_wide_child(&mut state.scratch.dir_wide_buf, name_wide);
                if probe_untracked_dir(state, matcher, is_canceled) {
                    found_untracked = true;
                }
                state.scratch.dir_wide_buf.truncate(saved_wide_len);
            }
        }
    }

    state.scratch.rel_buf.truncate(saved_rel_len);

    if lb > 0 {
        state.tc.bytes.fetch_add(lb, Ordering::Relaxed);
    }
    if lf > 0 {
        state.tc.files.fetch_add(lf, Ordering::Relaxed);
    }
    if ld > 0 {
        state.tc.dirs.fetch_add(ld, Ordering::Relaxed);
    }

    matcher.truncate(saved_rule_len);
    found_untracked
}

fn read_u32_le(buf: &[u8], pos: &mut usize) -> Option<u32> {
    if *pos + 4 > buf.len() {
        return None;
    }
    let v = u32::from_le_bytes(buf[*pos..*pos + 4].try_into().ok()?);
    *pos += 4;
    Some(v)
}

fn read_str_le(buf: &[u8], pos: &mut usize) -> Option<String> {
    let len = read_u32_le(buf, pos)? as usize;
    if *pos + len > buf.len() {
        return None;
    }
    let s = std::str::from_utf8(&buf[*pos..*pos + len]).ok()?.to_string();
    *pos += len;
    Some(s)
}

fn parse_scan_specs(buf: &[u8]) -> Option<Vec<ScanTargetInput>> {
    let mut pos = 0usize;
    let count = read_u32_le(buf, &mut pos)? as usize;
    let mut out = Vec::with_capacity(count);
    for _ in 0..count {
        let worktree_path = read_str_le(buf, &mut pos)?;
        let repo_git_dir = read_str_le(buf, &mut pos)?;
        let index_path = read_str_le(buf, &mut pos)?;
        let head_tree_hex = read_str_le(buf, &mut pos)?;
        let flags = read_u32_le(buf, &mut pos)?;
        out.push(ScanTargetInput {
            worktree_path,
            repo_git_dir,
            index_path,
            head_tree_oid: decode_hex_oid(&head_tree_hex),
            measure_size: (flags & SCAN_FLAG_MEASURE_SIZE) != 0,
            check_status: (flags & SCAN_FLAG_CHECK_STATUS) != 0,
            autocrlf: (flags & SCAN_FLAG_AUTOCRLF) != 0,
        });
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sha1_matches_known_git_blob_vectors() {
        // git hash-object -t blob /dev/null => e69de29bb2d1d6434b8b29ae775ad8c2e48c5391
        let empty = git_blob_sha1(b"");
        assert_eq!(empty, decode_hex_oid("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391").unwrap());

        // printf "hello\n" | git hash-object --stdin => ce013625030ba8dba906f756967f9e9ca394464a
        let hello = git_blob_sha1(b"hello\n");
        assert_eq!(hello, decode_hex_oid("ce013625030ba8dba906f756967f9e9ca394464a").unwrap());
    }

    #[test]
    fn crlf_normalization_handles_windows_line_endings() {
        let lf = strip_crlf_to_lf(b"hello\r\nworld\r\n").unwrap();
        assert_eq!(lf, b"hello\nworld\n");
        assert!(strip_crlf_to_lf(b"hello\nworld\n").is_none());
    }

    #[test]
    fn gitignore_handles_globs_anchored_dir_only_and_negation() {
        let mut rules = Vec::new();
        parse_gitignore_lines(
            "# comment\nnode_modules/\n*.log\n!important.log\n/build\n**/dist/**\nsrc/[a-c]?.txt\n",
            "",
            &mut rules,
        );
        assert!(is_path_ignored("node_modules", true, &rules));
        assert!(!is_path_ignored("node_modules", false, &rules));
        assert!(is_path_ignored("sub/debug.log", false, &rules));
        assert!(!is_path_ignored("important.log", false, &rules));
        assert!(is_path_ignored("build", false, &rules));
        assert!(!is_path_ignored("sub/build", false, &rules));
        assert!(is_path_ignored("a/b/dist/out.js", false, &rules));
        assert!(is_path_ignored("src/a1.txt", false, &rules));
        assert!(!is_path_ignored("src/d1.txt", false, &rules));

        // Verify O(1) IgnoreMatcher matches linear scan identically including push/truncate.
        let mut matcher = IgnoreMatcher::new();
        matcher.extend_from_slice(&rules);
        let probes = [
            ("node_modules", true),
            ("node_modules", false),
            ("sub/node_modules", true),
            ("sub/debug.log", false),
            ("important.log", false),
            ("sub/important.log", false),
            ("build", false),
            ("sub/build", false),
            ("a/b/dist/out.js", false),
            ("src/a1.txt", false),
            ("src/d1.txt", false),
            ("clean.rs", false),
        ];
        for (p, is_dir) in probes {
            assert_eq!(matcher.is_ignored(p, is_dir), is_path_ignored(p, is_dir, &rules), "mismatch for {p} ({is_dir})");
        }
        let saved = matcher.len();
        matcher.parse_lines("important.log\n*.tmp\n!keep.tmp\n", "");
        assert!(matcher.is_ignored("important.log", false));
        assert!(matcher.is_ignored("foo.tmp", false));
        assert!(!matcher.is_ignored("keep.tmp", false));
        matcher.truncate(saved);
        assert!(!matcher.is_ignored("important.log", false));
        assert!(!matcher.is_ignored("foo.tmp", false));
    }

    #[test]
    fn normalize_win_path_resolves_dots_and_slashes() {
        assert_eq!(normalize_win_path("C:/dev/repo/../wt/.git"), r"C:\dev\wt\.git");
        assert_eq!(strip_trailing_dot_git("C:/dev/wt/.git"), r"C:\dev\wt");
    }

    #[test]
    fn git_config_parser_extracts_origin_url_and_autocrlf() {
        let tmp = std::env::temp_dir().join(format!("dt_cfg_test_{}", std::process::id()));
        let _ = fs::create_dir_all(&tmp);
        let cfg = tmp.join("config");
        fs::write(
            &cfg,
            "[core]\n\tautocrlf = true\n[remote \"origin\"]\n\turl = https://github.com/org/repo.git # comment\n",
        )
        .unwrap();
        let (url, ac, has_inc) = parse_git_config(&cfg);
        assert_eq!(url, "https://github.com/org/repo.git");
        assert_eq!(ac, Some(true));
        assert!(!has_inc);
        let _ = fs::remove_dir_all(&tmp);
    }

    #[test]
    fn streaming_sha1_matches_large_crlf_file_across_chunk_boundary() {
        let tmp = std::env::temp_dir().join(format!("dt_stream_sha1_{}", std::process::id()));
        let _ = fs::create_dir_all(&tmp);
        let file_path = tmp.join("large.txt");
        // Build a >1 MB text file whose CRLF crosses the 65536-byte streaming boundary.
        let mut lf_content = Vec::with_capacity(1_150_000);
        let mut crlf_content = Vec::with_capacity(1_250_000);
        while crlf_content.len() < 1_100_000 {
            let line = b"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde";
            lf_content.extend_from_slice(line);
            lf_content.push(b'\n');
            crlf_content.extend_from_slice(line);
            crlf_content.extend_from_slice(b"\r\n");
        }
        fs::write(&file_path, &crlf_content).unwrap();

        let expected_oid = git_blob_sha1(&lf_content);
        let wide: Vec<u16> = file_path.to_string_lossy().encode_utf16().collect();
        let ext = to_extended_wide(&wide);
        let no_nul = &ext[..ext.len() - 1];
        let mut read_buf = Vec::new();
        let mut lf_buf = Vec::new();

        // With autocrlf=true and eol=lf attributes, CRLF file matching LF blob is Clean.
        let clean = verify_file_content(
            no_nul,
            crlf_content.len() as u64,
            &expected_oid,
            true,
            GitAttrFlags { has_custom_filter: false, has_minus_text: false, has_text_eol: true },
            &mut read_buf,
            &mut lf_buf,
        );
        assert!(matches!(clean, FileCheckResult::Clean));

        // With -text attribute and CRLF-only diff, cleanly falls back to git.
        let fb = verify_file_content(
            no_nul,
            crlf_content.len() as u64,
            &expected_oid,
            true,
            GitAttrFlags { has_custom_filter: false, has_minus_text: true, has_text_eol: false },
            &mut read_buf,
            &mut lf_buf,
        );
        assert!(matches!(fb, FileCheckResult::FallbackFilter));

        // If content genuinely differs, reports Modified even with -text!
        let wrong_oid = git_blob_sha1(b"different");
        let modified = verify_file_content(
            no_nul,
            crlf_content.len() as u64,
            &wrong_oid,
            true,
            GitAttrFlags { has_custom_filter: false, has_minus_text: true, has_text_eol: false },
            &mut read_buf,
            &mut lf_buf,
        );
        assert!(matches!(modified, FileCheckResult::Modified));

        let _ = fs::remove_dir_all(&tmp);
    }

    #[test]
    fn batch_measure_dirs_sums_multiple_folders() {
        let tmp = std::env::temp_dir().join(format!("dt_batch_measure_{}", std::process::id()));
        let d1 = tmp.join("one");
        let d2 = tmp.join("two");
        let _ = fs::remove_dir_all(&tmp);
        fs::create_dir_all(d1.join("sub")).unwrap();
        fs::create_dir_all(&d2).unwrap();
        fs::write(d1.join("a.bin"), vec![1u8; 100]).unwrap();
        fs::write(d1.join("sub").join("b.bin"), vec![2u8; 250]).unwrap();
        fs::write(d2.join("c.bin"), vec![3u8; 500]).unwrap();

        let p1: Vec<u16> = d1.to_string_lossy().encode_utf16().collect();
        let p2: Vec<u16> = d2.to_string_lossy().encode_utf16().collect();
        let mut concat = Vec::new();
        concat.extend_from_slice(&p1);
        concat.extend_from_slice(&p2);
        let offsets = [0u32, p1.len() as u32, concat.len() as u32];
        let mut results = [FastBatchMeasureItem::default(); 2];

        fast_measure_dirs_batch(&concat, &offsets, 4, None, &mut results, None, std::ptr::null_mut());
        assert_eq!(results[0].total_bytes, 350);
        assert_eq!(results[0].total_files, 2);
        assert_eq!(results[1].total_bytes, 500);
        assert_eq!(results[1].total_files, 1);

        let _ = fs::remove_dir_all(&tmp);
    }
}
