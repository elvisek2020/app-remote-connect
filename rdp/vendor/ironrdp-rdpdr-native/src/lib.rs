//! Filesystem backends for RDP drive redirection, cut down for RemoteApps; see ../../README.md.
#![warn(unsafe_op_in_unsafe_fn)]
#![warn(invalid_reference_casting)]

#[cfg(unix)]
mod nix;
#[cfg(unix)]
pub use nix::backend::NixRdpdrBackend;

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub use windows::WindowsRdpdrBackend;
