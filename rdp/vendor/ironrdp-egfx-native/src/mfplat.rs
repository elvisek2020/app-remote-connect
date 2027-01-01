//! RemoteApps: the functions of `mfplat.dll`, loaded on first use.
//!
//! N editions of Windows come without this library. Linked the usual way, it would keep the whole RDP
//! library from loading there; loaded this way, only H.264 is missing.

use core::ffi::c_void;
use std::sync::OnceLock;

use windows::Win32::Foundation::E_POINTER;
use windows::Win32::Media::MediaFoundation::{IMFMediaBuffer, IMFMediaType, IMFSample};
use windows::Win32::System::LibraryLoader::{GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW};
use windows::core::{HRESULT, Interface, PCSTR, Result, s, w};

type Create = unsafe extern "system" fn(*mut *mut c_void) -> HRESULT;

struct Functions {
    startup: unsafe extern "system" fn(u32, u32) -> HRESULT,
    shutdown: unsafe extern "system" fn() -> HRESULT,
    create_media_type: Create,
    create_memory_buffer: unsafe extern "system" fn(u32, *mut *mut c_void) -> HRESULT,
    create_sample: Create,
}

fn load() -> Result<Functions> {
    // Only the system directory is searched, so nobody can slip in a library of the same name.
    // SAFETY: a constant name. The library stays loaded until the process ends.
    let library = unsafe { LoadLibraryExW(w!("mfplat.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32) }?;
    let find = |name: PCSTR| {
        // SAFETY: a loaded library and a constant name.
        unsafe { GetProcAddress(library, name) }.ok_or_else(windows::core::Error::from_thread)
    };
    let (startup, shutdown, create_media_type) = (find(s!("MFStartup"))?, find(s!("MFShutdown"))?, find(s!("MFCreateMediaType"))?);
    let (create_memory_buffer, create_sample) = (find(s!("MFCreateMemoryBuffer"))?, find(s!("MFCreateSample"))?);
    // SAFETY: the signatures are those of mfapi.h.
    Ok(unsafe {
        Functions {
            startup: core::mem::transmute::<unsafe extern "system" fn() -> isize, unsafe extern "system" fn(u32, u32) -> HRESULT>(startup),
            shutdown: core::mem::transmute::<unsafe extern "system" fn() -> isize, unsafe extern "system" fn() -> HRESULT>(shutdown),
            create_media_type: core::mem::transmute::<unsafe extern "system" fn() -> isize, Create>(create_media_type),
            create_memory_buffer: core::mem::transmute::<
                unsafe extern "system" fn() -> isize,
                unsafe extern "system" fn(u32, *mut *mut c_void) -> HRESULT,
            >(create_memory_buffer),
            create_sample: core::mem::transmute::<unsafe extern "system" fn() -> isize, Create>(create_sample),
        }
    })
}

fn functions() -> Result<&'static Functions> {
    static FUNCTIONS: OnceLock<Result<Functions>> = OnceLock::new();
    FUNCTIONS.get_or_init(load).as_ref().map_err(Clone::clone)
}

/// Takes over the object `create` returns.
///
/// # Safety
/// `create` fills in an object of the interface `T`.
unsafe fn created<T: Interface>(create: impl FnOnce(*mut *mut c_void) -> HRESULT) -> Result<T> {
    let mut object = core::ptr::null_mut();
    create(&mut object).ok()?;
    if object.is_null() {
        return Err(E_POINTER.into());
    }
    // SAFETY: the caller's promise; the reference is ours.
    Ok(unsafe { T::from_raw(object) })
}

/// # Safety
/// COM is initialized on this thread, and [`shutdown`] follows a success.
pub(crate) unsafe fn startup(version: u32, flags: u32) -> Result<()> {
    // SAFETY: the caller's promise.
    unsafe { (functions()?.startup)(version, flags) }.ok()
}

/// # Safety
/// Balances a successful [`startup`].
pub(crate) unsafe fn shutdown() -> Result<()> {
    // SAFETY: the caller's promise.
    unsafe { (functions()?.shutdown)() }.ok()
}

pub(crate) fn create_media_type() -> Result<IMFMediaType> {
    let create = functions()?.create_media_type;
    // SAFETY: the out pointer is valid, and the function creates this interface.
    unsafe { created(|object| create(object)) }
}

pub(crate) fn create_memory_buffer(size: u32) -> Result<IMFMediaBuffer> {
    let create = functions()?.create_memory_buffer;
    // SAFETY: as above.
    unsafe { created(|object| create(size, object)) }
}

pub(crate) fn create_sample() -> Result<IMFSample> {
    let create = functions()?.create_sample;
    // SAFETY: as above.
    unsafe { created(|object| create(object)) }
}
