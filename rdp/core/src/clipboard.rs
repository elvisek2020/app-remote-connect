//! Textová schránka. Obsah se přenáší, až když si o něj druhá strana řekne.

use std::sync::{Arc, Mutex};

use ironrdp_client::rdp::RdpInputSender;
use ironrdp_cliprdr::backend::{ClipboardMessage, CliprdrBackend, CliprdrBackendFactory};
use ironrdp_cliprdr::pdu::{
    ClipboardFormat, ClipboardFormatId, ClipboardGeneralCapabilityFlags, FileContentsRequest, FileContentsResponse, FormatDataRequest,
    FormatDataResponse, LockDataId,
};
use ironrdp_core::impl_as_any;

use crate::RdpCallbacks;

/// Formáty, kterými správci hesel ve Windows označují obsah, jenž se nemá nikam přenášet.
const CONFIDENTIAL: [&str; 2] = ["ExcludeClipboardContentFromMonitorProcessing", "Clipboard Viewer Ignore"];
const MAXIMUM_TEXT: usize = 16 << 20;
/// Větší zpráva by podle IronRDP ukončila celou relaci. Text nad `MAXIMUM_TEXT` se proto přijme a zahodí a tahle mez jen
/// brání serveru, aby zabral všechnu paměť.
const MAXIMUM_MESSAGE: usize = 256 << 20;

/// Text zdejší schránky, který si můžou Windows vyžádat.
pub type LocalText = Arc<Mutex<Option<String>>>;

pub fn formats(local: &LocalText) -> Vec<ClipboardFormat> {
    let has_text = local.lock().is_ok_and(|text| text.is_some());
    if has_text { vec![ClipboardFormat::new(ClipboardFormatId::CF_UNICODETEXT)] } else { Vec::new() }
}

fn is_offered(formats: &[ClipboardFormat]) -> bool {
    let is_confidential = |format: &ClipboardFormat| format.name().is_some_and(|name| CONFIDENTIAL.contains(&name.value()));
    formats.iter().any(|format| format.id() == ClipboardFormatId::CF_UNICODETEXT) && !formats.iter().any(is_confidential)
}

fn to_windows(text: &str) -> String {
    text.replace("\r\n", "\n").replace('\n', "\r\n")
}

fn from_windows(text: &str) -> String {
    text.trim_end_matches('\0').replace("\r\n", "\n")
}

pub struct Factory {
    pub input: RdpInputSender,
    pub local: LocalText,
    pub callbacks: RdpCallbacks,
}

impl CliprdrBackendFactory for Factory {
    fn build_cliprdr_backend(&self) -> Box<dyn CliprdrBackend> {
        Box::new(Backend { input: self.input.clone(), local: Arc::clone(&self.local), callbacks: self.callbacks })
    }
}

struct Backend {
    input: RdpInputSender,
    local: LocalText,
    callbacks: RdpCallbacks,
}

impl std::fmt::Debug for Backend {
    // Bez obsahu schránky, aby se nedostal do výpisů.
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("clipboard::Backend")
    }
}

impl_as_any!(Backend);

impl CliprdrBackend for Backend {
    fn max_message_size(&self) -> Option<usize> {
        Some(MAXIMUM_MESSAGE)
    }

    fn temporary_directory(&self) -> &str {
        ".cliprdr"
    }

    fn client_capabilities(&self) -> ClipboardGeneralCapabilityFlags {
        ClipboardGeneralCapabilityFlags::empty()
    }

    fn on_ready(&mut self) {}

    fn on_request_format_list(&mut self) {
        let _ = self.input.send_clipboard(ClipboardMessage::SendInitiateCopy(formats(&self.local)));
    }

    fn on_process_negotiated_capabilities(&mut self, _: ClipboardGeneralCapabilityFlags) {}

    fn on_remote_copy(&mut self, available_formats: &[ClipboardFormat]) {
        // I nepřenosný obsah se musí oznámit: ruší platnost předchozí nabídky.
        (self.callbacks.clipboard_offer)(self.callbacks.context, is_offered(available_formats));
    }

    fn on_format_data_request(&mut self, request: FormatDataRequest) {
        let text = self.local.lock().ok().and_then(|text| text.clone());
        let response = match text {
            Some(text) if request.format == ClipboardFormatId::CF_UNICODETEXT => FormatDataResponse::new_unicode_string(&to_windows(&text)),
            _ => FormatDataResponse::new_error(),
        };
        let _ = self.input.send_clipboard(ClipboardMessage::SendFormatData(response));
    }

    fn on_format_data_response(&mut self, response: FormatDataResponse<'_>) {
        let text = if response.is_error() || response.data().len() > MAXIMUM_TEXT { None } else { response.to_unicode_string().ok() };
        match text.as_deref().map(from_windows) {
            Some(text) => (self.callbacks.clipboard_text)(self.callbacks.context, text.as_ptr(), text.len()),
            None => (self.callbacks.clipboard_text)(self.callbacks.context, std::ptr::null(), 0),
        }
    }

    fn on_file_contents_request(&mut self, _: FileContentsRequest) {}
    fn on_file_contents_response(&mut self, _: FileContentsResponse<'_>) {}
    fn on_lock(&mut self, _: LockDataId) {}
    fn on_unlock(&mut self, _: LockDataId) {}
}

#[cfg(test)]
mod tests {
    use ironrdp_cliprdr::pdu::ClipboardFormatName;

    use super::*;

    #[test]
    fn converts_line_ends() {
        assert_eq!(to_windows("a\nb\r\nc"), "a\r\nb\r\nc");
        assert_eq!(from_windows("a\r\nb\0"), "a\nb");
    }

    #[test]
    fn confidential_content_is_not_offered() {
        let text = ClipboardFormat::new(ClipboardFormatId::CF_UNICODETEXT);
        let marker = ClipboardFormat::new(ClipboardFormatId::new(0xC123)).with_name(ClipboardFormatName::new(CONFIDENTIAL[0]));
        assert!(is_offered(std::slice::from_ref(&text)));
        assert!(!is_offered(&[text, marker.clone()]));
        assert!(!is_offered(&[marker]));
        assert!(!is_offered(&[]));
    }
}
