//! Grafický kanál (MS-RDPEGFX). Když ho klient otevře, server přes něj překreslí plochu jinými barvami než klasickým
//! obrazem, takže je vidět, že se opravdu použil:
//!
//! - vlevo nahoře zelená: H.264 (AVC420), a bez něj jednobarevná výplň,
//! - vlevo dole oranžová: H.264 s plnými barvami (AVC444), a bez něj výplň,
//! - vpravo fialová: vždy výplň.

use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, OnceLock};

use ironrdp_dvc::encode_dvc_messages;
use ironrdp_egfx::pdu::{Avc420Region, CapabilitiesAdvertisePdu, CapabilitySet, Color};
use ironrdp_egfx::server::{GraphicsPipelineHandler, GraphicsPipelineServer};
use ironrdp_pdu::geometry::ExclusiveRectangle;
use ironrdp_server::{DesktopSize, EgfxServerMessage, GfxContext, GfxServerFactory, ServerEvent, ServerEventSender};
use ironrdp_svc::ChannelFlags;
use tokio::sync::mpsc::UnboundedSender;

use crate::pcm::{Block, key_frame};

const GREEN: [u8; 3] = [0x20, 0xA0, 0x40];
const ORANGE: [u8; 3] = [0xE0, 0x80, 0x20];
const PURPLE: [u8; 3] = [0x80, 0x20, 0xA0];

struct Handler;

impl GraphicsPipelineHandler for Handler {
    fn capabilities_advertise(&mut self, _: &CapabilitiesAdvertisePdu) {}
    fn on_ready(&mut self, _: &CapabilitySet) {}
}

/// Kudy se posílají zprávy klientovi. Server ho předá továrně, kreslí ale plocha.
pub type Sender = Arc<OnceLock<UnboundedSender<ServerEvent>>>;

pub struct Factory(pub Sender);

impl ServerEventSender for Factory {
    fn set_sender(&mut self, sender: UnboundedSender<ServerEvent>) {
        let _ = self.0.set(sender);
    }
}

impl GfxServerFactory for Factory {
    fn build_gfx_handler(&self, _: GfxContext) -> Box<dyn GraphicsPipelineHandler> {
        Box::new(Handler)
    }
}

/// Převod na Y, U a V podle BT.709 v plném rozsahu, jak ho předepisuje MS-RDPEGFX 3.3.8.3.1.
fn yuv([r, g, b]: [u8; 3]) -> [u8; 3] {
    let [r, g, b] = [r, g, b].map(f64::from);
    let y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    [y, (b - y) / 1.8556 + 128.0, (r - y) / 1.5748 + 128.0].map(|value| value.round().clamp(0.0, 255.0) as u8)
}

/// Obraz přes celou plochu v jedné barvě.
fn picture(size: DesktopSize, block: Block) -> Vec<u8> {
    // Dva snímky po sobě nesmí mít stejné číslo.
    static INDEX: AtomicU32 = AtomicU32::new(0);
    key_frame(u32::from(size.width.div_ceil(16)), u32::from(size.height.div_ceil(16)), None, INDEX.fetch_add(1, Ordering::Relaxed), |_, _| block)
}

fn fill([r, g, b]: [u8; 3]) -> Color {
    Color { b, g, r, xa: 0xFF }
}

/// Překreslí plochu. Vrátí zprávu pro klienta, nebo nic, dokud klient kanál neotevřel.
pub fn draw(server: &mut GraphicsPipelineServer, size: DesktopSize) -> Option<ServerEvent> {
    if !server.is_ready() {
        return None;
    }
    let (width, height, half, middle) = (size.width, size.height, size.width / 2, size.height / 2);
    server.resize(width, height);
    let surface = server.create_surface(width, height)?;
    server.map_surface_to_output(surface, 0, 0);
    let region = |top, bottom| Avc420Region { left: 0, top, right: half, bottom, quantization_parameter: 20, quality: 100 };
    let rectangle = |left, top, right, bottom| vec![ExclusiveRectangle { left, top, right, bottom }];

    let mut sent = vec![server.try_send_solid_fill(surface, fill(PURPLE), rectangle(half, 0, width, height), 0)];
    sent.push(if server.supports_avc420() {
        let [y, u, v] = yuv(GREEN);
        server.try_send_avc420_frame(surface, &picture(size, [y, y, u, v]), &[region(0, middle)], 0)
    } else {
        server.try_send_solid_fill(surface, fill(GREEN), rectangle(0, 0, half, middle), 0)
    });
    sent.push(if server.supports_avc444() {
        let [y, u, v] = yuv(ORANGE);
        // Druhý obraz nese barvy, které se do prvního nevešly: liché řádky U a V po osmi střídavě v jasu (MS-RDPEGFX 3.3.8.3.2).
        let region = [region(middle, height)];
        server.try_send_avc444_frame(surface, &picture(size, [y, y, u, v]), &region, Some(&picture(size, [u, v, u, v])), Some(&region), 0)
    } else {
        server.try_send_solid_fill(surface, fill(ORANGE), rectangle(0, middle, half, height), 0)
    });
    let kind = match (server.supports_avc420(), server.supports_avc444()) {
        (_, true) => "h264-444",
        (true, _) => "h264-420",
        _ => "bez",
    };
    println!("graficky kanal {kind} {width}x{height}{}", if sent.iter().all(Result::is_ok) { "" } else { " CHYBA" });
    let messages = server.drain_output();
    let messages = encode_dvc_messages(server.channel_id()?, messages, ChannelFlags::SHOW_PROTOCOL).ok()?;
    Some(ServerEvent::Egfx(EgfxServerMessage::SendMessages { messages }))
}
