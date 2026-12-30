//! Ties the server programs to GM Tools: if the tool closes in any way, Windows closes them too.
use std::ffi::c_void;
use std::os::windows::io::AsRawHandle;
use std::process::Child;

#[repr(C)]
#[derive(Default)]
struct BasicLimits {
    process_time: i64,
    job_time: i64,
    flags: u32,
    min_working_set: usize,
    max_working_set: usize,
    active_processes: u32,
    affinity: usize,
    priority: u32,
    scheduling: u32,
}

#[repr(C)]
#[derive(Default)]
struct ExtendedLimits {
    basic: BasicLimits,
    io: [u64; 6],
    process_memory: usize,
    job_memory: usize,
    peak_process_memory: usize,
    peak_job_memory: usize,
}

#[link(name = "Kernel32")]
unsafe extern "system" {
    fn CreateJobObjectW(attributes: *const c_void, name: *const u16) -> *mut c_void;
    fn SetInformationJobObject(job: *mut c_void, class: i32, info: *const c_void, size: u32) -> i32;
    fn AssignProcessToJobObject(job: *mut c_void, process: *mut c_void) -> i32;
    fn CloseHandle(handle: *mut c_void) -> i32;
}

pub struct Job(*mut c_void);
unsafe impl Send for Job {}

impl Job {
    pub fn new() -> Result<Self, String> {
        const KILL_ON_CLOSE: u32 = 0x2000;
        const EXTENDED_LIMIT_INFORMATION: i32 = 9;
        let mut limits = ExtendedLimits::default();
        limits.basic.flags = KILL_ON_CLOSE;
        unsafe {
            let job = Job(CreateJobObjectW(std::ptr::null(), std::ptr::null()));
            let size = std::mem::size_of::<ExtendedLimits>() as u32;
            if job.0.is_null() || SetInformationJobObject(job.0, EXTENDED_LIMIT_INFORMATION, (&limits as *const ExtendedLimits).cast(), size) == 0 {
                return Err(format!("Windows no pudo agrupar los programas de Mint: {}", std::io::Error::last_os_error()));
            }
            Ok(job)
        }
    }

    pub fn add(&self, child: &Child) -> Result<(), String> {
        match unsafe { AssignProcessToJobObject(self.0, child.as_raw_handle().cast()) } {
            0 => Err(std::io::Error::last_os_error().to_string()),
            _ => Ok(()),
        }
    }
}

impl Drop for Job {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { CloseHandle(self.0) };
        }
    }
}
