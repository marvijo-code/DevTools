mod fast_delete;
mod fast_walk;
mod fast_worktree;
mod win32;

use std::ffi::c_void;
use std::sync::atomic::AtomicBool;

pub use fast_delete::{BatchDeleteProgressCb, FastDeleteResult};
pub use fast_walk::{FastMeasureResult, NativeWalkTree};
pub use fast_worktree::{
    BatchMeasureProgressCb, FastBatchMeasureItem, FastWorktreeScanResult, NativeByteBuffer, WorktreeScanProgressCb,
};

const API_VERSION: u32 = 3;

#[no_mangle]
pub extern "C" fn dt_api_version() -> u32 {
    API_VERSION
}

/// Fast multi-threaded deletion of a file, directory junction, or entire directory tree.
/// `path_ptr` is a UTF-16 buffer of length `path_len` (without requiring NUL termination).
/// `keep_root`: non-zero empties directory contents while keeping the root directory.
/// `worker_count`: 0 = auto (4..24 based on CPU cores).
/// `cancel_ptr`: optional pointer to an i32/AtomicBool cancel flag (non-zero = cancel).
#[no_mangle]
pub unsafe extern "C" fn dt_fast_delete_path(
    path_ptr: *const u16,
    path_len: u32,
    keep_root: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
) -> FastDeleteResult {
    if path_ptr.is_null() || path_len == 0 {
        return FastDeleteResult::default();
    }
    let slice = std::slice::from_raw_parts(path_ptr, path_len as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_delete::fast_delete(slice, keep_root != 0, worker_count as usize, cancel)
}

/// Deletes `count` paths in ONE shared NT-native worker pool and invokes `progress_cb` as each root finishes.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_delete_paths_batch(
    paths_utf16: *const u16,
    total_u16_len: u32,
    path_offsets: *const u32,
    count: u32,
    keep_root: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
    results_out: *mut FastDeleteResult,
    progress_cb: Option<BatchDeleteProgressCb>,
    user_data: *mut c_void,
) {
    if paths_utf16.is_null() || path_offsets.is_null() || results_out.is_null() || count == 0 {
        return;
    }
    let paths_slice = std::slice::from_raw_parts(paths_utf16, total_u16_len as usize);
    let offsets_slice = std::slice::from_raw_parts(path_offsets, (count as usize) + 1);
    let results_slice = std::slice::from_raw_parts_mut(results_out, count as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_delete::fast_delete_batch(
        paths_slice,
        offsets_slice,
        keep_root != 0,
        worker_count as usize,
        cancel,
        results_slice,
        progress_cb,
        user_data,
    );
}

/// Fast multi-threaded directory tree walker returning a CSR-ready folder tree with per-folder hashes.
/// Caller must free the returned pointer with `dt_free_walk_tree`.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_walk_tree(
    path_ptr: *const u16,
    path_len: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
) -> *mut NativeWalkTree {
    if path_ptr.is_null() || path_len == 0 {
        return std::ptr::null_mut();
    }
    let slice = std::slice::from_raw_parts(path_ptr, path_len as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_walk::fast_walk_tree(slice, worker_count as usize, cancel)
}

#[no_mangle]
pub unsafe extern "C" fn dt_free_walk_tree(tree_ptr: *mut NativeWalkTree) {
    fast_walk::free_walk_tree(tree_ptr);
}

/// Fast multi-threaded single-directory measurement (bytes, files, dirs, content hash).
#[no_mangle]
pub unsafe extern "C" fn dt_fast_measure_dir(
    path_ptr: *const u16,
    path_len: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
) -> FastMeasureResult {
    if path_ptr.is_null() || path_len == 0 {
        return FastMeasureResult::default();
    }
    let slice = std::slice::from_raw_parts(path_ptr, path_len as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_walk::fast_measure_dir(slice, worker_count as usize, cancel)
}

#[no_mangle]
pub unsafe extern "C" fn dt_free_byte_buffer(ptr: *mut NativeByteBuffer) {
    fast_worktree::free_byte_buffer(ptr);
}

/// Zero-process worktree discovery across all repositories under `root_ptr`.
/// Caller must free the returned buffer with `dt_free_byte_buffer`.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_discover_worktrees(
    root_ptr: *const u16,
    root_len: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
) -> *mut NativeByteBuffer {
    if root_ptr.is_null() || root_len == 0 {
        return std::ptr::null_mut();
    }
    let slice = std::slice::from_raw_parts(root_ptr, root_len as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_worktree::fast_discover_worktrees(slice, worker_count as usize, cancel)
}

/// Re-reads refs, base tip, remote origin URL, and origin branch list for a single repository.
/// Caller must free the returned buffer with `dt_free_byte_buffer`.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_read_repo_refs(
    repo_ptr: *const u16,
    repo_len: u32,
) -> *mut NativeByteBuffer {
    if repo_ptr.is_null() || repo_len == 0 {
        return std::ptr::null_mut();
    }
    let slice = std::slice::from_raw_parts(repo_ptr, repo_len as usize);
    fast_worktree::fast_read_repo_refs(slice)
}

/// Measures `count` directories in ONE shared Rust work-stealing thread pool.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_measure_dirs_batch(
    paths_utf16: *const u16,
    total_u16_len: u32,
    path_offsets: *const u32,
    count: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
    results_out: *mut FastBatchMeasureItem,
    progress_cb: Option<BatchMeasureProgressCb>,
    user_data: *mut c_void,
) {
    if paths_utf16.is_null() || path_offsets.is_null() || results_out.is_null() || count == 0 {
        return;
    }
    let paths_slice = std::slice::from_raw_parts(paths_utf16, total_u16_len as usize);
    let offsets_slice = std::slice::from_raw_parts(path_offsets, (count as usize) + 1);
    let results_slice = std::slice::from_raw_parts_mut(results_out, count as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_worktree::fast_measure_dirs_batch(
        paths_slice,
        offsets_slice,
        worker_count as usize,
        cancel,
        results_slice,
        progress_cb,
        user_data,
    );
}

/// Scans `count` worktrees in ONE shared Rust thread pool for combined directory sizing + pure-Rust git status.
#[no_mangle]
pub unsafe extern "C" fn dt_fast_scan_worktrees_batch(
    spec_ptr: *const u8,
    spec_len: u32,
    count: u32,
    worker_count: u32,
    cancel_ptr: *const u8,
    results_out: *mut FastWorktreeScanResult,
    progress_cb: Option<WorktreeScanProgressCb>,
    user_data: *mut c_void,
) {
    if spec_ptr.is_null() || spec_len == 0 || results_out.is_null() || count == 0 {
        return;
    }
    let spec_slice = std::slice::from_raw_parts(spec_ptr, spec_len as usize);
    let results_slice = std::slice::from_raw_parts_mut(results_out, count as usize);
    let cancel = if cancel_ptr.is_null() {
        None
    } else {
        Some(&*(cancel_ptr as *const AtomicBool))
    };
    fast_worktree::fast_scan_worktrees_batch(
        spec_slice,
        worker_count as usize,
        cancel,
        results_slice,
        progress_cb,
        user_data,
    );
}
