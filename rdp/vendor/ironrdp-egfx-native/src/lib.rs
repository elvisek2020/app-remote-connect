//! Náhrada knihovny ironrdp-egfx-native, která dekodér H.264 nenabízí. Důvod je v ../README.md.
#![cfg(windows)]

pub use ironrdp_egfx::decode::YuvMatrix;
use ironrdp_egfx::decode::{DecodedFrame, DecoderError, DecoderResult, H264Decoder};

/// Nikdy nevznikne.
pub enum MediaFoundationH264Decoder {}

impl MediaFoundationH264Decoder {
    pub fn new(_: YuvMatrix) -> DecoderResult<Self> {
        Err(DecoderError::msg("tahle knihovna nemá dekodér H.264"))
    }
}

impl H264Decoder for MediaFoundationH264Decoder {
    fn decode(&mut self, _: &[u8]) -> DecoderResult<DecodedFrame> {
        match *self {}
    }
}
