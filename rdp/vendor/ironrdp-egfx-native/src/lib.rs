//! The Media Foundation H.264 decoder of ironrdp-egfx-native, changed for RemoteApps; see ../../README.md.

#[cfg(windows)]
mod media_foundation;
#[cfg(windows)]
mod mfplat;

#[cfg(windows)]
pub use media_foundation::{MediaFoundationH264Decoder, YuvMatrix};
