//! Měření jedné relace. Zapisuje ho vlákno relace, číst se může kdykoli odjinud.

use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// Použité kódování, stejné hodnoty jsou v `remote_rdp.h`.
const ENCODING_CLASSIC: u32 = 1;
const ENCODING_PIPELINE: u32 = 2;
const ENCODING_H264: u32 = 3;

pub const FOLDER_SHARED: u32 = 1;
pub const FOLDER_FAILED: u32 = 2;

/// Jak dlouho po posledním snímku H.264 se změny obrazu počítají k němu. Server kodeky míchá podle obsahu.
const H264_RECENT: Duration = Duration::from_secs(1);
/// Jak dlouho smí dekodér jen chybovat, než se relace ukončí. Obraz by jinak zůstal stát: další klíčový snímek server
/// sám poslat nemusí a požádat o něj nejde.
const DECODER_PATIENCE: Duration = Duration::from_secs(2);

#[derive(Default)]
struct Decoding {
    last: Option<Instant>,
    failing_since: Option<Instant>,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Broken {
    /// Dekodér už obraz dával. Nové spojení začne klíčovým snímkem.
    Lost,
    /// Nerozbalil nic, nové spojení by dopadlo stejně.
    Unusable,
}

#[derive(Default)]
pub struct Statistics {
    /// Přijaté bajty včetně režie šifrování; přičítá je ironrdp-tls.
    pub received: Arc<AtomicU64>,
    frames: AtomicU64,
    encoding: AtomicU32,
    folder: AtomicU32,
    has_pipeline: AtomicBool,
    decoding: Mutex<Decoding>,
}

impl Statistics {
    pub fn received(&self) -> u64 {
        self.received.load(Relaxed)
    }

    pub fn frames(&self) -> u64 {
        self.frames.load(Relaxed)
    }

    pub fn encoding(&self) -> u32 {
        self.encoding.load(Relaxed)
    }

    pub fn folder(&self) -> u32 {
        self.folder.load(Relaxed)
    }

    pub fn set_folder(&self, state: u32) {
        self.folder.store(state, Relaxed);
    }

    pub fn pipeline_opened(&self) {
        self.has_pipeline.store(true, Relaxed);
    }

    pub fn presented(&self) {
        self.frames.fetch_add(1, Relaxed);
    }

    pub fn updated(&self) {
        let is_h264 = || self.decoding.lock().is_ok_and(|decoding| decoding.last.is_some_and(|last| last.elapsed() < H264_RECENT));
        let encoding = match self.has_pipeline.load(Relaxed) {
            false => ENCODING_CLASSIC,
            true if is_h264() => ENCODING_H264,
            true => ENCODING_PIPELINE,
        };
        self.encoding.store(encoding, Relaxed);
    }

    pub fn decoded(&self, is_picture: bool) {
        let Ok(mut decoding) = self.decoding.lock() else { return };
        let now = Instant::now();
        if is_picture {
            *decoding = Decoding { last: Some(now), failing_since: None };
        } else {
            decoding.failing_since.get_or_insert(now);
        }
    }

    pub fn broken_decoder(&self, now: Instant) -> Option<Broken> {
        let decoding = self.decoding.lock().ok()?;
        let since = decoding.failing_since?;
        (now.saturating_duration_since(since) >= DECODER_PATIENCE).then_some(if decoding.last.is_some() { Broken::Lost } else { Broken::Unusable })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encoding_follows_what_the_server_really_uses() {
        let statistics = Statistics::default();
        assert_eq!(statistics.encoding(), 0);
        statistics.updated();
        assert_eq!(statistics.encoding(), ENCODING_CLASSIC);
        statistics.pipeline_opened();
        statistics.updated();
        assert_eq!(statistics.encoding(), ENCODING_PIPELINE);
        statistics.decoded(false);
        statistics.updated();
        assert_eq!(statistics.encoding(), ENCODING_PIPELINE);
        statistics.decoded(true);
        statistics.updated();
        assert_eq!(statistics.encoding(), ENCODING_H264);
    }

    #[test]
    fn a_decoder_that_only_fails_ends_the_session() {
        let statistics = Statistics::default();
        let later = || Instant::now() + DECODER_PATIENCE;
        assert_eq!(statistics.broken_decoder(later()), None);
        statistics.decoded(false);
        assert_eq!(statistics.broken_decoder(Instant::now()), None);
        assert_eq!(statistics.broken_decoder(later()), Some(Broken::Unusable));
        statistics.decoded(true);
        assert_eq!(statistics.broken_decoder(later()), None);
        statistics.decoded(false);
        assert_eq!(statistics.broken_decoder(later()), Some(Broken::Lost));
    }
}
