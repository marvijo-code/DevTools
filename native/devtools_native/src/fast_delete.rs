use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::thread;
use std::time::Duration;

use crate::win32::*;

const FILE_DISPOSITION_INFORMATION_LEGACY_CLASS: ULONG = 13;
const FILE_SHARD_THRESHOLD: usize = 64;
const FILE_SHARD_CHUNK_SIZE: usize = 64;
const DIR_QUERY_BUF_SIZE: usize = 64 * 1024;
const LARGE_FILE_SORT_THRESHOLD: u64 = 64 * 1024;

static ACTIVE_DELETE_OPS: AtomicUsize = AtomicUsize::new(0);

#[repr(C)]
#[derive(Default, Debug, Clone, Copy)]
pub struct FastDeleteResult {
    pub files_deleted: u64,
    pub dirs_deleted: u64,
    pub bytes_freed: u64,
    pub skipped: u64,
    pub root_removed: u32,
    pub last_error: u32,
}

pub type BatchDeleteProgressCb =
    unsafe extern "C" fn(index: u32, result: *const FastDeleteResult, user_data: *mut c_void);

struct ActiveOpGuard;
impl ActiveOpGuard {
    fn enter() -> (Self, usize) {
        let prev = ACTIVE_DELETE_OPS.fetch_add(1, Ordering::AcqRel);
        (Self, prev + 1)
    }
}
impl Drop for ActiveOpGuard {
    fn drop(&mut self) {
        ACTIVE_DELETE_OPS.fetch_sub(1, Ordering::AcqRel);
    }
}

fn pick_worker_count(requested: usize, active_ops: usize) -> usize {
    if requested > 0 {
        return requested.clamp(1, 24);
    }
    let cores = thread::available_parallelism().map(|n| n.get()).unwrap_or(8);
    if active_ops <= 1 {
        cores.clamp(8, 16)
    } else {
        (cores / 2).clamp(4, 8)
    }
}

#[inline]
fn ntstatus_to_win32(status: NTSTATUS) -> DWORD {
    unsafe { RtlNtStatusToDosError(status) }
}

#[inline]
fn is_already_gone_status(status: NTSTATUS) -> bool {
    status == STATUS_OBJECT_NAME_NOT_FOUND
        || status == STATUS_OBJECT_PATH_NOT_FOUND
        || status == STATUS_DELETE_PENDING
}

/// Sets POSIX + ignore-readonly delete disposition on an open handle, falling back to legacy
/// `FileDispositionInformation` on filesystems that do not support `FileDispositionInformationEx`.
#[inline]
unsafe fn set_delete_disposition(handle: HANDLE) -> NTSTATUS {
    let mut iosb = IO_STATUS_BLOCK {
        Status: 0,
        Information: 0,
    };
    let info = FILE_DISPOSITION_INFO_EX_STRUCT {
        Flags: FILE_DISPOSITION_FLAG_DELETE
            | FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
            | FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
    };
    let st = NtSetInformationFile(
        handle,
        &mut iosb,
        &info as *const _ as LPCVOID,
        std::mem::size_of::<FILE_DISPOSITION_INFO_EX_STRUCT>() as ULONG,
        FILE_DISPOSITION_INFORMATION_EX_CLASS,
    );
    if st >= 0 || st == STATUS_DIRECTORY_NOT_EMPTY || st == STATUS_ACCESS_DENIED || st == STATUS_SHARING_VIOLATION {
        return st;
    }
    // Fallback for FAT32/exFAT/SMB shares that do not implement FileDispositionInformationEx.
    let legacy_delete: u8 = 1;
    NtSetInformationFile(
        handle,
        &mut iosb,
        &legacy_delete as *const u8 as LPCVOID,
        1,
        FILE_DISPOSITION_INFORMATION_LEGACY_CLASS,
    )
}

/// Deletes a file relative to an open parent directory handle (`RootDirectory`).
#[inline]
unsafe fn delete_file_relative(parent_handle: HANDLE, name: &[u16]) -> Result<(), DWORD> {
    let mut us = UNICODE_STRING {
        Length: (name.len() * 2) as USHORT,
        MaximumLength: (name.len() * 2) as USHORT,
        Buffer: name.as_ptr() as *mut u16,
    };
    let mut oa = OBJECT_ATTRIBUTES {
        Length: std::mem::size_of::<OBJECT_ATTRIBUTES>() as ULONG,
        RootDirectory: parent_handle,
        ObjectName: &mut us,
        Attributes: OBJ_CASE_INSENSITIVE,
        SecurityDescriptor: std::ptr::null_mut(),
        SecurityQualityOfService: std::ptr::null_mut(),
    };

    let base_opts = FILE_NON_DIRECTORY_FILE | FILE_OPEN_REPARSE_POINT | FILE_OPEN_NO_RECALL;
    let mut handle: HANDLE = std::ptr::null_mut();
    let mut iosb = IO_STATUS_BLOCK {
        Status: 0,
        Information: 0,
    };
    let mut st = NtOpenFile(&mut handle, DELETE, &mut oa, &mut iosb, FILE_SHARE_ALL, base_opts);

    if st == STATUS_ACCESS_DENIED {
        st = NtOpenFile(
            &mut handle,
            DELETE,
            &mut oa,
            &mut iosb,
            FILE_SHARE_ALL,
            base_opts | FILE_OPEN_FOR_BACKUP_INTENT,
        );
    } else if st == STATUS_SHARING_VIOLATION {
        thread::yield_now();
        st = NtOpenFile(&mut handle, DELETE, &mut oa, &mut iosb, FILE_SHARE_ALL, base_opts);
    }

    if st < 0 {
        if is_already_gone_status(st) {
            return Ok(());
        }
        return Err(ntstatus_to_win32(st));
    }

    let st_del = set_delete_disposition(handle);
    NtClose(handle);

    if st_del >= 0 || is_already_gone_status(st_del) {
        return Ok(());
    }
    Err(ntstatus_to_win32(st_del))
}

/// Unlinks a directory reparse point (junction or directory symlink) relative to `parent_handle`
/// WITHOUT ever recursing into its target.
#[inline]
unsafe fn unlink_reparse_dir_relative(parent_handle: HANDLE, name: &[u16]) -> Result<(), DWORD> {
    let mut us = UNICODE_STRING {
        Length: (name.len() * 2) as USHORT,
        MaximumLength: (name.len() * 2) as USHORT,
        Buffer: name.as_ptr() as *mut u16,
    };
    let mut oa = OBJECT_ATTRIBUTES {
        Length: std::mem::size_of::<OBJECT_ATTRIBUTES>() as ULONG,
        RootDirectory: parent_handle,
        ObjectName: &mut us,
        Attributes: OBJ_CASE_INSENSITIVE,
        SecurityDescriptor: std::ptr::null_mut(),
        SecurityQualityOfService: std::ptr::null_mut(),
    };

    let mut handle: HANDLE = std::ptr::null_mut();
    let mut iosb = IO_STATUS_BLOCK {
        Status: 0,
        Information: 0,
    };
    let base_opts = FILE_DIRECTORY_FILE | FILE_OPEN_REPARSE_POINT;
    let mut st = NtOpenFile(&mut handle, DELETE, &mut oa, &mut iosb, FILE_SHARE_ALL, base_opts);
    if st == STATUS_ACCESS_DENIED {
        st = NtOpenFile(
            &mut handle,
            DELETE,
            &mut oa,
            &mut iosb,
            FILE_SHARE_ALL,
            base_opts | FILE_OPEN_FOR_BACKUP_INTENT,
        );
    }
    if st < 0 {
        if is_already_gone_status(st) {
            return Ok(());
        }
        return Err(ntstatus_to_win32(st));
    }

    let st_del = set_delete_disposition(handle);
    NtClose(handle);

    if st_del >= 0 || is_already_gone_status(st_del) {
        return Ok(());
    }
    Err(ntstatus_to_win32(st_del))
}

fn delete_standalone_file(path_nul: &[u16], attrs: DWORD) -> Result<(), DWORD> {
    unsafe {
        let handle = CreateFileW(
            path_nul.as_ptr(),
            DELETE,
            FILE_SHARE_ALL,
            std::ptr::null_mut(),
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_OPEN_NO_RECALL,
            std::ptr::null_mut(),
        );
        if handle != INVALID_HANDLE_VALUE {
            let st = set_delete_disposition(handle);
            CloseHandle(handle);
            if st >= 0 || is_already_gone_status(st) {
                return Ok(());
            }
        }
        if (attrs & (FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_HIDDEN)) != 0 {
            SetFileAttributesW(path_nul.as_ptr(), FILE_ATTRIBUTE_NORMAL);
        }
        if DeleteFileW(path_nul.as_ptr()) != 0 {
            return Ok(());
        }
        let err = GetLastError();
        if err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND {
            return Ok(());
        }
        Err(err)
    }
}

fn remove_standalone_dir_or_reparse(path_nul: &[u16], attrs: DWORD) -> Result<(), DWORD> {
    unsafe {
        let handle = CreateFileW(
            path_nul.as_ptr(),
            DELETE,
            FILE_SHARE_ALL,
            std::ptr::null_mut(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            std::ptr::null_mut(),
        );
        if handle != INVALID_HANDLE_VALUE {
            let st = set_delete_disposition(handle);
            CloseHandle(handle);
            if st >= 0 || is_already_gone_status(st) {
                return Ok(());
            }
        }
        if (attrs & (FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_SYSTEM)) != 0 {
            SetFileAttributesW(path_nul.as_ptr(), FILE_ATTRIBUTE_NORMAL);
        }
        if RemoveDirectoryW(path_nul.as_ptr()) != 0 {
            return Ok(());
        }
        let err = GetLastError();
        if err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND {
            return Ok(());
        }
        Err(err)
    }
}

struct RootState {
    index: usize,
    files_deleted: AtomicU64,
    dirs_deleted: AtomicU64,
    bytes_freed: AtomicU64,
    skipped: AtomicU64,
    root_removed: AtomicU32,
    last_error: AtomicU32,
    completed: AtomicBool,
    results_ptr: usize,
    results_len: usize,
    progress_cb: Option<BatchDeleteProgressCb>,
    user_data: usize,
    queue_notify: OnceLock<Arc<WorkQueue>>,
}

impl RootState {
    fn record_error(&self, err: DWORD) {
        if err != 0 {
            let _ = self.last_error.compare_exchange(0, err, Ordering::Relaxed, Ordering::Relaxed);
        }
    }

    fn snapshot(&self) -> FastDeleteResult {
        FastDeleteResult {
            files_deleted: self.files_deleted.load(Ordering::Relaxed),
            dirs_deleted: self.dirs_deleted.load(Ordering::Relaxed),
            bytes_freed: self.bytes_freed.load(Ordering::Relaxed),
            skipped: self.skipped.load(Ordering::Relaxed),
            root_removed: self.root_removed.load(Ordering::Relaxed),
            last_error: self.last_error.load(Ordering::Relaxed),
        }
    }

    fn mark_finished(&self) {
        if self.completed.swap(true, Ordering::AcqRel) {
            return;
        }
        let res = self.snapshot();
        if self.results_ptr != 0 && self.index < self.results_len {
            unsafe {
                let slot = (self.results_ptr as *mut FastDeleteResult).add(self.index);
                *slot = res;
            }
        }
        if let Some(cb) = self.progress_cb {
            unsafe {
                cb(self.index as u32, &res as *const FastDeleteResult, self.user_data as *mut c_void);
            }
        }
        if let Some(q) = self.queue_notify.get() {
            q.on_root_finished();
        }
    }
}

struct DirNode {
    handle: AtomicUsize,
    remaining_children: AtomicUsize,
    parent: Option<Arc<DirNode>>,
    root: Arc<RootState>,
    delete_on_finish: bool,
    is_root_dir: bool,
}

impl Drop for DirNode {
    fn drop(&mut self) {
        let raw = self.handle.swap(0, Ordering::AcqRel);
        if raw != 0 {
            unsafe {
                NtClose(raw as HANDLE);
            }
        }
    }
}

impl DirNode {
    #[inline]
    fn raw_handle(&self) -> HANDLE {
        self.handle.load(Ordering::Acquire) as HANDLE
    }

    fn complete_child(self: &Arc<Self>, canceled: bool) {
        if self.remaining_children.fetch_sub(1, Ordering::AcqRel) != 1 {
            return;
        }

        let mut current: Option<Arc<DirNode>> = Some(Arc::clone(self));
        while let Some(node) = current {
            let raw = node.handle.swap(0, Ordering::AcqRel);
            if raw != 0 {
                let h = raw as HANDLE;
                if node.delete_on_finish && !canceled {
                    let mut st = unsafe { set_delete_disposition(h) };
                    if st == STATUS_DIRECTORY_NOT_EMPTY {
                        for _ in 0..2 {
                            thread::sleep(Duration::from_millis(5));
                            st = unsafe { set_delete_disposition(h) };
                            if st >= 0 || st != STATUS_DIRECTORY_NOT_EMPTY {
                                break;
                            }
                        }
                    }
                    unsafe {
                        NtClose(h);
                    }
                    if st >= 0 || is_already_gone_status(st) {
                        node.root.dirs_deleted.fetch_add(1, Ordering::Relaxed);
                        if node.is_root_dir {
                            node.root.root_removed.store(1, Ordering::Relaxed);
                        }
                    } else {
                        node.root.skipped.fetch_add(1, Ordering::Relaxed);
                        node.root.record_error(ntstatus_to_win32(st));
                    }
                } else {
                    unsafe {
                        NtClose(h);
                    }
                }
            }

            if node.is_root_dir {
                node.root.mark_finished();
                break;
            }

            if let Some(ref parent) = node.parent {
                if parent.remaining_children.fetch_sub(1, Ordering::AcqRel) == 1 {
                    current = Some(Arc::clone(parent));
                } else {
                    break;
                }
            } else {
                break;
            }
        }
    }
}

enum WorkItem {
    OpenDir(Arc<DirNode>),
    SubDir {
        parent: Arc<DirNode>,
        name: Vec<u16>,
    },
    FileShard {
        dir: Arc<DirNode>,
        files: Vec<(Vec<u16>, u64)>,
    },
}

struct QueueInner {
    deque: VecDeque<WorkItem>,
    pending_roots: VecDeque<Arc<DirNode>>,
}

struct WorkQueue {
    inner: Mutex<QueueInner>,
    cv: Condvar,
    queued_approx: AtomicUsize,
    active: AtomicUsize,
    in_flight_roots: AtomicUsize,
    workers: usize,
    closed: AtomicBool,
}

impl WorkQueue {
    fn new(mut roots: VecDeque<Arc<DirNode>>, workers: usize) -> Self {
        let total = roots.len();
        let mut deque = VecDeque::with_capacity(64);
        let (initial_queued, initial_in_flight) = if let Some(first) = roots.pop_front() {
            deque.push_back(WorkItem::OpenDir(first));
            (1, 1)
        } else {
            (0, 0)
        };
        Self {
            inner: Mutex::new(QueueInner {
                deque,
                pending_roots: roots,
            }),
            cv: Condvar::new(),
            queued_approx: AtomicUsize::new(initial_queued),
            active: AtomicUsize::new(total),
            in_flight_roots: AtomicUsize::new(initial_in_flight),
            workers,
            closed: AtomicBool::new(total == 0),
        }
    }

    fn on_root_finished(&self) {
        let mut prev = self.in_flight_roots.load(Ordering::Acquire);
        while prev > 0 {
            match self.in_flight_roots.compare_exchange_weak(
                prev,
                prev - 1,
                Ordering::AcqRel,
                Ordering::Acquire,
            ) {
                Ok(_) => break,
                Err(actual) => prev = actual,
            }
        }
        if prev <= 2 {
            let _guard = self.inner.lock().unwrap();
            self.cv.notify_all();
        }
    }

    #[inline]
    fn is_low(&self, threshold: usize) -> bool {
        self.queued_approx.load(Ordering::Relaxed) < threshold
    }

    #[inline]
    fn reserve_active(&self, count: usize) {
        if count > 0 {
            self.active.fetch_add(count, Ordering::AcqRel);
        }
    }

    fn push_shared_already_active(&self, mut batch: Vec<WorkItem>) {
        if batch.is_empty() {
            return;
        }
        let n = batch.len();
        let mut guard = self.inner.lock().unwrap();
        for item in batch.drain(..) {
            guard.deque.push_back(item);
        }
        self.queued_approx.store(guard.deque.len(), Ordering::Relaxed);
        if n == 1 {
            self.cv.notify_one();
        } else {
            self.cv.notify_all();
        }
    }

    fn pop(&self, cancel: &AtomicBool) -> Option<WorkItem> {
        let mut guard = self.inner.lock().unwrap();
        loop {
            if cancel.load(Ordering::Relaxed) {
                return None;
            }
            if let Some(item) = guard.deque.pop_back() {
                self.queued_approx.store(guard.deque.len(), Ordering::Relaxed);
                return Some(item);
            }
            // Strict root-focused scheduling: blast Root #1 to completion first so the UI removes
            // rows and reclaims disk space immediately. Only pull the next root when:
            // - zero roots are currently in flight, OR
            // - at most 1 root is in flight AND its remaining work is down to a small tail (< workers/2).
            let pending_count = guard.pending_roots.len();
            if pending_count > 0 {
                let in_flight = self.in_flight_roots.load(Ordering::Acquire);
                let live_items_in_flight = self.active.load(Ordering::Acquire).saturating_sub(pending_count);
                let tail_threshold = (self.workers / 2).max(2);
                if in_flight == 0 || (in_flight < 2 && live_items_in_flight <= tail_threshold) {
                    if let Some(next_root) = guard.pending_roots.pop_front() {
                        self.in_flight_roots.fetch_add(1, Ordering::AcqRel);
                        return Some(WorkItem::OpenDir(next_root));
                    }
                }
            }
            if self.closed.load(Ordering::Acquire) || self.active.load(Ordering::Acquire) == 0 {
                self.closed.store(true, Ordering::Release);
                self.cv.notify_all();
                return None;
            }
            guard = self.cv.wait(guard).unwrap();
        }
    }

    fn complete_one(&self) {
        if self.active.fetch_sub(1, Ordering::AcqRel) == 1 {
            let _guard = self.inner.lock().unwrap();
            self.closed.store(true, Ordering::Release);
            self.cv.notify_all();
        }
    }

    fn drain_canceled(&self) {
        let (items, roots): (Vec<WorkItem>, Vec<Arc<DirNode>>) = {
            let mut guard = self.inner.lock().unwrap();
            let items: Vec<_> = guard.deque.drain(..).collect();
            let roots: Vec<_> = guard.pending_roots.drain(..).collect();
            self.queued_approx.store(0, Ordering::Relaxed);
            self.closed.store(true, Ordering::Release);
            self.cv.notify_all();
            (items, roots)
        };
        for item in items {
            match item {
                WorkItem::OpenDir(dir) => dir.complete_child(true),
                WorkItem::SubDir { parent, .. } => parent.complete_child(true),
                WorkItem::FileShard { dir, .. } => dir.complete_child(true),
            }
        }
        for root in roots {
            root.complete_child(true);
        }
    }
}

fn open_root_dir_node(
    path_utf16: &[u16],
    keep_root: bool,
    root_state: Arc<RootState>,
) -> Option<Arc<DirNode>> {
    if path_utf16.is_empty() {
        root_state.mark_finished();
        return None;
    }

    let root_nul = to_extended_wide(path_utf16);
    let root_attrs = unsafe { GetFileAttributesW(root_nul.as_ptr()) };
    if root_attrs == u32::MAX {
        let err = unsafe { GetLastError() };
        if err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND {
            if !keep_root {
                root_state.root_removed.store(1, Ordering::Relaxed);
            }
        } else {
            root_state.record_error(err);
            root_state.skipped.fetch_add(1, Ordering::Relaxed);
        }
        root_state.mark_finished();
        return None;
    }

    let is_dir = (root_attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
    let is_reparse = (root_attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

    if !is_dir {
        if !keep_root {
            match delete_standalone_file(&root_nul, root_attrs) {
                Ok(()) => {
                    root_state.files_deleted.fetch_add(1, Ordering::Relaxed);
                    root_state.root_removed.store(1, Ordering::Relaxed);
                }
                Err(err) => {
                    root_state.skipped.fetch_add(1, Ordering::Relaxed);
                    root_state.record_error(err);
                }
            }
        }
        root_state.mark_finished();
        return None;
    }

    if is_reparse {
        if !keep_root {
            match remove_standalone_dir_or_reparse(&root_nul, root_attrs) {
                Ok(()) => {
                    root_state.dirs_deleted.fetch_add(1, Ordering::Relaxed);
                    root_state.root_removed.store(1, Ordering::Relaxed);
                }
                Err(err) => {
                    root_state.skipped.fetch_add(1, Ordering::Relaxed);
                    root_state.record_error(err);
                }
            }
        }
        root_state.mark_finished();
        return None;
    }

    let mut nt_path = to_nt_path(path_utf16);
    let mut us = UNICODE_STRING {
        Length: (nt_path.len() * 2) as USHORT,
        MaximumLength: (nt_path.len() * 2) as USHORT,
        Buffer: nt_path.as_mut_ptr(),
    };
    let mut oa = OBJECT_ATTRIBUTES {
        Length: std::mem::size_of::<OBJECT_ATTRIBUTES>() as ULONG,
        RootDirectory: std::ptr::null_mut(),
        ObjectName: &mut us,
        Attributes: OBJ_CASE_INSENSITIVE,
        SecurityDescriptor: std::ptr::null_mut(),
        SecurityQualityOfService: std::ptr::null_mut(),
    };
    let access = if keep_root {
        FILE_LIST_DIRECTORY | SYNCHRONIZE
    } else {
        FILE_LIST_DIRECTORY | DELETE | SYNCHRONIZE
    };
    let opts = FILE_DIRECTORY_FILE
        | FILE_SYNCHRONOUS_IO_NONALERT
        | FILE_OPEN_REPARSE_POINT
        | FILE_OPEN_FOR_BACKUP_INTENT;

    let mut handle: HANDLE = std::ptr::null_mut();
    let mut iosb = IO_STATUS_BLOCK {
        Status: 0,
        Information: 0,
    };
    let st = unsafe { NtOpenFile(&mut handle, access, &mut oa, &mut iosb, FILE_SHARE_ALL, opts) };
    if st < 0 {
        if is_already_gone_status(st) {
            if !keep_root {
                root_state.root_removed.store(1, Ordering::Relaxed);
            }
        } else {
            root_state.skipped.fetch_add(1, Ordering::Relaxed);
            root_state.record_error(ntstatus_to_win32(st));
        }
        root_state.mark_finished();
        return None;
    }

    Some(Arc::new(DirNode {
        handle: AtomicUsize::new(handle as usize),
        remaining_children: AtomicUsize::new(1),
        parent: None,
        root: root_state,
        delete_on_finish: !keep_root,
        is_root_dir: true,
    }))
}

fn dispatch_subdirs(
    dir: &Arc<DirNode>,
    subdirs: &mut Vec<Vec<u16>>,
    local_stack: &mut Vec<WorkItem>,
    share_buf: &mut Vec<WorkItem>,
    queue: &WorkQueue,
    workers: usize,
) {
    if subdirs.is_empty() {
        return;
    }
    let count = subdirs.len();
    dir.remaining_children.fetch_add(count, Ordering::AcqRel);
    queue.reserve_active(count);

    for name in subdirs.drain(..) {
        local_stack.push(WorkItem::SubDir {
            parent: Arc::clone(dir),
            name,
        });
    }

    let low_threshold = workers.saturating_mul(2).max(4);
    if local_stack.len() >= 2 && queue.is_low(low_threshold) {
        let share = if queue.is_low(workers) {
            local_stack.len() - 1
        } else {
            (local_stack.len() / 2).max(1)
        };
        share_buf.clear();
        for _ in 0..share {
            if let Some(w) = local_stack.pop() {
                share_buf.push(w);
            }
        }
        if !share_buf.is_empty() {
            queue.push_shared_already_active(std::mem::take(share_buf));
        }
    }
}

fn process_dir_node(
    dir: &Arc<DirNode>,
    query_buf: &mut [u8],
    wide_arena: &mut Vec<u16>,
    file_spans: &mut Vec<(usize, usize, u64)>,
    subdirs: &mut Vec<Vec<u16>>,
    local_stack: &mut Vec<WorkItem>,
    share_buf: &mut Vec<WorkItem>,
    queue: &WorkQueue,
    workers: usize,
    is_canceled: &impl Fn() -> bool,
) {
    let dir_handle = dir.raw_handle();
    if dir_handle.is_null() {
        dir.complete_child(is_canceled());
        return;
    }

    wide_arena.clear();
    file_spans.clear();
    subdirs.clear();
    let mut has_large_file = false;
    let mut local_files: u64 = 0;
    let mut local_dirs: u64 = 0;
    let mut local_bytes: u64 = 0;
    let mut local_skipped: u64 = 0;
    let mut local_err: DWORD = 0;

    // Complete NtQueryDirectoryFile enumeration BEFORE unlinking/dispatching children so we never
    // contend with FILE_SYNCHRONOUS_IO_NONALERT's FILE_OBJECT lock or NTFS dir-index churn.
    let mut restart: u8 = 1;
    loop {
        if is_canceled() {
            break;
        }
        let mut iosb = IO_STATUS_BLOCK {
            Status: 0,
            Information: 0,
        };
        let st = unsafe {
            NtQueryDirectoryFile(
                dir_handle,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut iosb,
                query_buf.as_mut_ptr() as LPVOID,
                query_buf.len() as ULONG,
                FILE_DIRECTORY_INFORMATION_CLASS,
                0,
                std::ptr::null_mut(),
                restart,
            )
        };
        restart = 0;
        if st == STATUS_NO_MORE_FILES || iosb.Information == 0 {
            break;
        }
        if st < 0 {
            if !is_already_gone_status(st) {
                local_skipped += 1;
                if local_err == 0 {
                    local_err = ntstatus_to_win32(st);
                }
            }
            break;
        }

        let mut offset = 0usize;
        loop {
            if is_canceled() {
                break;
            }
            let entry = unsafe { &*(query_buf.as_ptr().add(offset) as *const FILE_DIRECTORY_INFORMATION) };
            let name_len = (entry.FileNameLength as usize) / 2;
            let name_ptr = std::ptr::addr_of!(entry.FileName) as *const u16;
            let name = unsafe { std::slice::from_raw_parts(name_ptr, name_len) };

            if !is_dot_or_dotdot(name) {
                let attrs = entry.FileAttributes;
                if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                    if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                        match unsafe { unlink_reparse_dir_relative(dir_handle, name) } {
                            Ok(()) => local_dirs += 1,
                            Err(err) => {
                                local_skipped += 1;
                                if local_err == 0 {
                                    local_err = err;
                                }
                            }
                        }
                    } else {
                        subdirs.push(name.to_vec());
                    }
                } else {
                    let size = if entry.EndOfFile > 0 {
                        entry.EndOfFile as u64
                    } else {
                        0
                    };
                    if size >= LARGE_FILE_SORT_THRESHOLD {
                        has_large_file = true;
                    }
                    let start = wide_arena.len();
                    wide_arena.extend_from_slice(name);
                    file_spans.push((start, name_len, size));
                }
            }

            if entry.NextEntryOffset == 0 {
                break;
            }
            offset += entry.NextEntryOffset as usize;
        }
    }

    if !is_canceled() {
        // Dispatch discovered subdirectories first so idle workers stay saturated immediately.
        if !subdirs.is_empty() {
            dispatch_subdirs(dir, subdirs, local_stack, share_buf, queue, workers);
        }

        if !file_spans.is_empty() {
            if has_large_file && file_spans.len() > 16 {
                file_spans.sort_unstable_by(|a, b| b.2.cmp(&a.2));
            }

            // Delete up to FILE_SHARD_THRESHOLD files directly inline from our reusable wide_arena
            // (zero per-file Vec<u16> heap allocation!).
            let inline_count = if file_spans.len() <= FILE_SHARD_THRESHOLD {
                file_spans.len()
            } else {
                let tail = &file_spans[FILE_SHARD_CHUNK_SIZE..];
                let mut shards: Vec<WorkItem> = Vec::with_capacity((tail.len() + FILE_SHARD_CHUNK_SIZE - 1) / FILE_SHARD_CHUNK_SIZE);
                for slice in tail.chunks(FILE_SHARD_CHUNK_SIZE) {
                    let mut owned = Vec::with_capacity(slice.len());
                    for &(start, len, size) in slice {
                        owned.push((wide_arena[start..start + len].to_vec(), size));
                    }
                    shards.push(WorkItem::FileShard {
                        dir: Arc::clone(dir),
                        files: owned,
                    });
                }
                if !shards.is_empty() {
                    dir.remaining_children.fetch_add(shards.len(), Ordering::AcqRel);
                    queue.reserve_active(shards.len());
                    queue.push_shared_already_active(shards);
                }
                FILE_SHARD_CHUNK_SIZE
            };

            for &(start, len, size) in &file_spans[..inline_count] {
                if is_canceled() {
                    break;
                }
                let name = &wide_arena[start..start + len];
                match unsafe { delete_file_relative(dir_handle, name) } {
                    Ok(()) => {
                        local_files += 1;
                        local_bytes += size;
                    }
                    Err(err) => {
                        local_skipped += 1;
                        if local_err == 0 {
                            local_err = err;
                        }
                    }
                }
            }
        }
    }

    if local_files > 0 {
        dir.root.files_deleted.fetch_add(local_files, Ordering::Relaxed);
    }
    if local_dirs > 0 {
        dir.root.dirs_deleted.fetch_add(local_dirs, Ordering::Relaxed);
    }
    if local_bytes > 0 {
        dir.root.bytes_freed.fetch_add(local_bytes, Ordering::Relaxed);
    }
    if local_skipped > 0 {
        dir.root.skipped.fetch_add(local_skipped, Ordering::Relaxed);
    }
    if local_err != 0 {
        dir.root.record_error(local_err);
    }

    dir.complete_child(is_canceled());
}

fn run_delete_pool(
    roots: VecDeque<Arc<DirNode>>,
    workers: usize,
    cancel_flag: Option<&AtomicBool>,
) {
    if roots.is_empty() {
        return;
    }

    let queue = Arc::new(WorkQueue::new(roots, workers));
    {
        let guard = queue.inner.lock().unwrap();
        for item in &guard.deque {
            if let WorkItem::OpenDir(ref dir) = item {
                let _ = dir.root.queue_notify.set(Arc::clone(&queue));
            }
        }
        for dir in &guard.pending_roots {
            let _ = dir.root.queue_notify.set(Arc::clone(&queue));
        }
    }
    let local_cancel = Arc::new(AtomicBool::new(false));
    let ext_cancel_ptr = cancel_flag.map(|c| c as *const AtomicBool as usize).unwrap_or(0);

    thread::scope(|s| {
        for _ in 0..workers {
            let queue = Arc::clone(&queue);
            let cancel = Arc::clone(&local_cancel);
            s.spawn(move || {
                let mut query_buf = vec![0u8; DIR_QUERY_BUF_SIZE];
                let mut wide_arena: Vec<u16> = Vec::with_capacity(4096);
                let mut file_spans: Vec<(usize, usize, u64)> = Vec::with_capacity(256);
                let mut subdirs: Vec<Vec<u16>> = Vec::with_capacity(32);
                let mut local_stack: Vec<WorkItem> = Vec::with_capacity(64);
                let mut share_buf: Vec<WorkItem> = Vec::with_capacity(32);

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
                    let next_item = if is_canceled() {
                        None
                    } else if let Some(item) = local_stack.pop() {
                        Some(item)
                    } else {
                        queue.pop(&cancel)
                    };

                    let Some(item) = next_item else {
                        break;
                    };

                    if is_canceled() {
                        match item {
                            WorkItem::OpenDir(dir) => dir.complete_child(true),
                            WorkItem::SubDir { parent, .. } => parent.complete_child(true),
                            WorkItem::FileShard { dir, .. } => dir.complete_child(true),
                        }
                        queue.complete_one();
                        break;
                    }

                    match item {
                        WorkItem::OpenDir(dir) => {
                            process_dir_node(
                                &dir,
                                &mut query_buf,
                                &mut wide_arena,
                                &mut file_spans,
                                &mut subdirs,
                                &mut local_stack,
                                &mut share_buf,
                                &queue,
                                workers,
                                &is_canceled,
                            );
                        }
                        WorkItem::SubDir { parent, name } => {
                            let parent_handle = parent.raw_handle();
                            if parent_handle.is_null() {
                                parent.complete_child(is_canceled());
                                queue.complete_one();
                                continue;
                            }

                            let mut us = UNICODE_STRING {
                                Length: (name.len() * 2) as USHORT,
                                MaximumLength: (name.len() * 2) as USHORT,
                                Buffer: name.as_ptr() as *mut u16,
                            };
                            let mut oa = OBJECT_ATTRIBUTES {
                                Length: std::mem::size_of::<OBJECT_ATTRIBUTES>() as ULONG,
                                RootDirectory: parent_handle,
                                ObjectName: &mut us,
                                Attributes: OBJ_CASE_INSENSITIVE,
                                SecurityDescriptor: std::ptr::null_mut(),
                                SecurityQualityOfService: std::ptr::null_mut(),
                            };
                            let base_opts = FILE_DIRECTORY_FILE
                                | FILE_SYNCHRONOUS_IO_NONALERT
                                | FILE_OPEN_REPARSE_POINT;
                            let mut sub_handle: HANDLE = std::ptr::null_mut();
                            let mut iosb = IO_STATUS_BLOCK {
                                Status: 0,
                                Information: 0,
                            };
                            let mut st = unsafe {
                                NtOpenFile(
                                    &mut sub_handle,
                                    FILE_LIST_DIRECTORY | DELETE | SYNCHRONIZE,
                                    &mut oa,
                                    &mut iosb,
                                    FILE_SHARE_ALL,
                                    base_opts,
                                )
                            };
                            if st == STATUS_ACCESS_DENIED {
                                st = unsafe {
                                    NtOpenFile(
                                        &mut sub_handle,
                                        FILE_LIST_DIRECTORY | DELETE | SYNCHRONIZE,
                                        &mut oa,
                                        &mut iosb,
                                        FILE_SHARE_ALL,
                                        base_opts | FILE_OPEN_FOR_BACKUP_INTENT,
                                    )
                                };
                            }
                            if st >= 0 {
                                let sub_node = Arc::new(DirNode {
                                    handle: AtomicUsize::new(sub_handle as usize),
                                    remaining_children: AtomicUsize::new(1),
                                    parent: Some(Arc::clone(&parent)),
                                    root: Arc::clone(&parent.root),
                                    delete_on_finish: true,
                                    is_root_dir: false,
                                });
                                process_dir_node(
                                    &sub_node,
                                    &mut query_buf,
                                    &mut wide_arena,
                                    &mut file_spans,
                                    &mut subdirs,
                                    &mut local_stack,
                                    &mut share_buf,
                                    &queue,
                                    workers,
                                    &is_canceled,
                                );
                            } else {
                                if !is_already_gone_status(st) {
                                    parent.root.skipped.fetch_add(1, Ordering::Relaxed);
                                    parent.root.record_error(ntstatus_to_win32(st));
                                }
                                parent.complete_child(is_canceled());
                            }
                        }
                        WorkItem::FileShard { dir, files } => {
                            let dir_handle = dir.raw_handle();
                            let mut lf = 0u64;
                            let mut lb = 0u64;
                            let mut ls = 0u64;
                            let mut le = 0u32;
                            if !dir_handle.is_null() {
                                for (name, size) in files {
                                    if is_canceled() {
                                        break;
                                    }
                                    match unsafe { delete_file_relative(dir_handle, &name) } {
                                        Ok(()) => {
                                            lf += 1;
                                            lb += size;
                                        }
                                        Err(err) => {
                                            ls += 1;
                                            if le == 0 {
                                                le = err;
                                            }
                                        }
                                    }
                                }
                            }
                            if lf > 0 {
                                dir.root.files_deleted.fetch_add(lf, Ordering::Relaxed);
                            }
                            if lb > 0 {
                                dir.root.bytes_freed.fetch_add(lb, Ordering::Relaxed);
                            }
                            if ls > 0 {
                                dir.root.skipped.fetch_add(ls, Ordering::Relaxed);
                            }
                            if le != 0 {
                                dir.root.record_error(le);
                            }
                            dir.complete_child(is_canceled());
                        }
                    }

                    queue.complete_one();
                }

                while let Some(item) = local_stack.pop() {
                    match item {
                        WorkItem::OpenDir(dir) => dir.complete_child(true),
                        WorkItem::SubDir { parent, .. } => parent.complete_child(true),
                        WorkItem::FileShard { dir, .. } => dir.complete_child(true),
                    }
                    queue.complete_one();
                }
            });
        }
    });

    if local_cancel.load(Ordering::Relaxed)
        || cancel_flag.map(|c| c.load(Ordering::Relaxed)).unwrap_or(false)
    {
        queue.drain_canceled();
    }
}

/// Deletes a file, directory junction, or entire directory tree using an NT-native multi-threaded
/// relative-handle engine (`NtQueryDirectoryFile` + `NtOpenFile(RootDirectory)` + `FileDispositionInformationEx`
/// with POSIX semantics and immediate bottom-up directory disposal).
pub fn fast_delete(
    path_utf16: &[u16],
    keep_root: bool,
    worker_count: usize,
    cancel_flag: Option<&AtomicBool>,
) -> FastDeleteResult {
    let (_guard, active_ops) = ActiveOpGuard::enter();
    let root_state = Arc::new(RootState {
        index: 0,
        files_deleted: AtomicU64::new(0),
        dirs_deleted: AtomicU64::new(0),
        bytes_freed: AtomicU64::new(0),
        skipped: AtomicU64::new(0),
        root_removed: AtomicU32::new(0),
        last_error: AtomicU32::new(0),
        completed: AtomicBool::new(false),
        results_ptr: 0,
        results_len: 0,
        progress_cb: None,
        user_data: 0,
        queue_notify: OnceLock::new(),
    });

    let Some(root_node) = open_root_dir_node(path_utf16, keep_root, Arc::clone(&root_state)) else {
        return root_state.snapshot();
    };

    let workers = pick_worker_count(worker_count, active_ops);
    let mut roots = VecDeque::with_capacity(1);
    roots.push_back(root_node);
    run_delete_pool(roots, workers, cancel_flag);

    root_state.mark_finished();
    root_state.snapshot()
}

/// Deletes `count` paths in ONE shared NT-native worker pool (eliminating multi-pool thread explosion
/// and NTFS lock contention). Roots are processed in caller order (first root first, so passing largest
/// targets first reclaims maximum disk space immediately) and `progress_cb` fires as each root completes.
pub fn fast_delete_batch(
    paths_utf16: &[u16],
    offsets: &[u32],
    keep_root: bool,
    worker_count: usize,
    cancel_flag: Option<&AtomicBool>,
    results_out: &mut [FastDeleteResult],
    progress_cb: Option<BatchDeleteProgressCb>,
    user_data: *mut c_void,
) {
    let count = results_out.len();
    if count == 0 || offsets.len() < count + 1 {
        return;
    }

    let (_guard, active_ops) = ActiveOpGuard::enter();
    let results_ptr = results_out.as_mut_ptr() as usize;
    let user_data_addr = user_data as usize;

    let mut root_states: Vec<Arc<RootState>> = Vec::with_capacity(count);
    let mut open_nodes: Vec<Arc<DirNode>> = Vec::with_capacity(count);

    for i in 0..count {
        let state = Arc::new(RootState {
            index: i,
            files_deleted: AtomicU64::new(0),
            dirs_deleted: AtomicU64::new(0),
            bytes_freed: AtomicU64::new(0),
            skipped: AtomicU64::new(0),
            root_removed: AtomicU32::new(0),
            last_error: AtomicU32::new(0),
            completed: AtomicBool::new(false),
            results_ptr,
            results_len: count,
            progress_cb,
            user_data: user_data_addr,
            queue_notify: OnceLock::new(),
        });
        root_states.push(Arc::clone(&state));

        if cancel_flag.map(|c| c.load(Ordering::Relaxed)).unwrap_or(false) {
            state.mark_finished();
            continue;
        }

        let start = offsets[i] as usize;
        let end = offsets[i + 1] as usize;
        if start <= end && end <= paths_utf16.len() {
            let slice = &paths_utf16[start..end];
            if let Some(node) = open_root_dir_node(slice, keep_root, state) {
                open_nodes.push(node);
            }
        } else {
            state.mark_finished();
        }
    }

    if !open_nodes.is_empty() {
        let workers = pick_worker_count(worker_count, active_ops);
        let roots: VecDeque<Arc<DirNode>> = open_nodes.into_iter().collect();
        run_delete_pool(roots, workers, cancel_flag);
    }

    for state in &root_states {
        state.mark_finished();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::os::windows::ffi::OsStrExt;
    use std::path::PathBuf;
    use std::process::Command;

    fn utf16(path: &PathBuf) -> Vec<u16> {
        path.as_os_str().encode_wide().collect()
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "devtools_fast_delete_test_{}_{}",
            name,
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn fast_delete_removes_nested_readonly_and_sharded_flat_dir() {
        let root = temp_dir("nested_sharded");
        let sub = root.join("a").join("b").join("c");
        fs::create_dir_all(&sub).unwrap();
        let ro = sub.join("readonly.txt");
        fs::write(&ro, b"readonly payload").unwrap();
        let mut perms = fs::metadata(&ro).unwrap().permissions();
        perms.set_readonly(true);
        fs::set_permissions(&ro, perms).unwrap();

        let flat = root.join("flat_many");
        fs::create_dir_all(&flat).unwrap();
        for i in 0..200 {
            fs::write(flat.join(format!("f_{i:03}.dat")), vec![0x55u8; 512]).unwrap();
        }

        let res = fast_delete(&utf16(&root), false, 0, None);
        assert_eq!(res.root_removed, 1);
        assert_eq!(res.files_deleted, 201);
        assert_eq!(res.skipped, 0);
        assert!(!root.exists());
    }

    #[test]
    fn fast_delete_keep_root_preserves_folder_and_empties_contents() {
        let root = temp_dir("keep_root");
        let sub = root.join("child");
        fs::create_dir_all(&sub).unwrap();
        fs::write(sub.join("a.txt"), b"hello").unwrap();
        fs::write(root.join("b.txt"), b"world").unwrap();

        let res = fast_delete(&utf16(&root), true, 0, None);
        assert_eq!(res.root_removed, 0);
        assert_eq!(res.files_deleted, 2);
        assert_eq!(res.skipped, 0);
        assert!(root.exists());
        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn fast_delete_unlinks_junction_without_deleting_target() {
        let root = temp_dir("junction_root");
        let target = temp_dir("junction_target");
        let sentinel = target.join("keep_me.txt");
        fs::write(&sentinel, b"must survive").unwrap();

        let link = root.join("linked_dir");
        let status = Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .arg(&link)
            .arg(&target)
            .status()
            .unwrap();
        assert!(status.success());
        assert!(link.join("keep_me.txt").exists());

        let res = fast_delete(&utf16(&root), false, 0, None);
        assert_eq!(res.root_removed, 1);
        assert!(!root.exists());
        assert!(sentinel.exists(), "Junction target contents must NEVER be deleted");
        let _ = fs::remove_dir_all(&target);
    }

    #[test]
    fn fast_delete_batch_removes_multiple_roots_and_fires_callback_once_each() {
        let base = temp_dir("batch_multi");
        let mut paths = Vec::new();
        for i in 0..4 {
            let p = base.join(format!("tree_{i}"));
            fs::create_dir_all(p.join("sub")).unwrap();
            for j in 0..10 {
                fs::write(p.join("sub").join(format!("file_{j}.txt")), b"12345").unwrap();
            }
            paths.push(p);
        }

        let mut flat: Vec<u16> = Vec::new();
        let mut offsets: Vec<u32> = Vec::with_capacity(paths.len() + 1);
        offsets.push(0);
        for p in &paths {
            flat.extend_from_slice(&utf16(p));
            offsets.push(flat.len() as u32);
        }

        let callback_hits = AtomicUsize::new(0);
        unsafe extern "C" fn on_done(_idx: u32, _res: *const FastDeleteResult, ud: *mut c_void) {
            let counter = &*(ud as *const AtomicUsize);
            counter.fetch_add(1, Ordering::Relaxed);
        }

        let mut results = vec![FastDeleteResult::default(); paths.len()];
        fast_delete_batch(
            &flat,
            &offsets,
            false,
            0,
            None,
            &mut results,
            Some(on_done),
            &callback_hits as *const AtomicUsize as *mut c_void,
        );

        assert_eq!(callback_hits.load(Ordering::Relaxed), paths.len());
        for (i, p) in paths.iter().enumerate() {
            assert_eq!(results[i].root_removed, 1);
            assert_eq!(results[i].files_deleted, 10);
            assert_eq!(results[i].bytes_freed, 50);
            assert!(!p.exists());
        }
        let _ = fs::remove_dir_all(&base);
    }
}
