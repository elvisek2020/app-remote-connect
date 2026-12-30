//! Vstup čekající na odeslání. Neztrácí nic kromě mezipoloh ukazatele, které nahradí poslední.

use std::collections::VecDeque;

use ironrdp_client::rdp::{RdpInputEvent, RdpInputSender};
use ironrdp_pdu::input::fast_path::FastPathInputEvent;
use ironrdp_pdu::input::mouse::PointerFlags;
use tokio::sync::mpsc::error::TrySendError;

/// Kolik událostí se pošle v jedné zprávě.
const BATCH: usize = 32;

#[derive(Default)]
pub struct InputQueue(VecDeque<FastPathInputEvent>);

fn is_move(event: &FastPathInputEvent) -> bool {
    matches!(event, FastPathInputEvent::MouseEvent(mouse) if mouse.flags == PointerFlags::MOVE)
}

impl InputQueue {
    pub fn push(&mut self, event: FastPathInputEvent) {
        if is_move(&event) && self.0.back().is_some_and(is_move) {
            self.0.pop_back();
        }
        self.0.push_back(event);
    }

    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }

    /// Odešle, co se vejde. Zbytek zůstane na příště.
    pub fn flush(&mut self, input: &RdpInputSender) {
        while !self.0.is_empty() {
            match input.try_reserve() {
                Ok(permit) => permit.send(RdpInputEvent::FastPath(self.0.drain(..self.0.len().min(BATCH)).collect())),
                Err(TrySendError::Full(())) => return,
                Err(TrySendError::Closed(())) => self.0.clear(),
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use ironrdp_pdu::input::MousePdu;
    use ironrdp_pdu::input::fast_path::KeyboardFlags;

    use super::*;

    fn mouse(flags: PointerFlags, x: u16) -> FastPathInputEvent {
        FastPathInputEvent::MouseEvent(MousePdu { flags, number_of_wheel_rotation_units: 0, x_position: x, y_position: 0 })
    }

    #[test]
    fn merges_moves_but_keeps_everything_else_in_order() {
        let mut queue = InputQueue::default();
        let press = PointerFlags::LEFT_BUTTON | PointerFlags::DOWN;
        for event in [mouse(PointerFlags::MOVE, 1), mouse(PointerFlags::MOVE, 2), mouse(press, 2), mouse(PointerFlags::MOVE, 3), mouse(PointerFlags::MOVE, 4), mouse(PointerFlags::LEFT_BUTTON, 4)] {
            queue.push(event);
        }
        assert_eq!(queue.0, [mouse(PointerFlags::MOVE, 2), mouse(press, 2), mouse(PointerFlags::MOVE, 4), mouse(PointerFlags::LEFT_BUTTON, 4)]);
    }

    #[test]
    fn a_full_channel_delays_input_but_loses_nothing() {
        let (sender, mut receiver) = RdpInputSender::channel(1);
        let mut queue = InputQueue::default();
        let key = |code: usize| FastPathInputEvent::KeyboardEvent(KeyboardFlags::empty(), u8::try_from(code).unwrap());
        (0..80).for_each(|code| queue.push(key(code)));
        let mut received = Vec::new();
        while !queue.is_empty() {
            queue.flush(&sender);
            while let Ok(RdpInputEvent::FastPath(events)) = receiver.try_recv() {
                received.extend(events);
            }
        }
        assert_eq!(received, (0..80).map(key).collect::<Vec<_>>());
    }
}
