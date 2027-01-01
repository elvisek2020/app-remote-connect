//! RemoteApps: keeps every connection of a session at the server the user asked for.
//!
//! The client library follows a Server Redirection PDU ([MS-RDPBCGR] 3.2.5.13.1) by itself. It connects to the target,
//! accepts the certificate the redirecting server reported for it, and sends it the same password. Every connection is
//! upgraded to TLS here before that, so this is where a connection to another server ends.
//!
//! [MS-RDPBCGR]: https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/

use std::any::Any;
use std::cell::RefCell;
use std::fmt;
use std::io;
use std::net::IpAddr;
use std::sync::Arc;

use tokio::net::TcpStream;

use crate::CertificateValidationCallback;

struct Allowed {
    endpoint: String,
    callback: CertificateValidationCallback,
    /// The address of the first connection, which no redirection could influence.
    address: Option<IpAddr>,
}

thread_local! {
    static ALLOWED: RefCell<Option<Allowed>> = const { RefCell::new(None) };
}

/// Lets connections upgraded on this thread from now on lead only to `endpoint`, with certificates decided by `callback`.
///
/// A thread rather than an argument for the same reason as in `count_received`.
pub fn only_endpoint(endpoint: String, callback: CertificateValidationCallback) {
    ALLOWED.set(Some(Allowed { endpoint, callback, address: None }));
}

/// The connection leads somewhere else than `only_endpoint` allows. Nothing was sent over TLS.
#[derive(Debug)]
pub struct OtherEndpoint(pub String);

impl fmt::Display for OtherEndpoint {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "the connection leads to another server: {}", self.0)
    }
}

impl std::error::Error for OtherEndpoint {}

/// The address `stream` is connected to, or `None` when it is not a TCP connection.
pub(crate) fn peer<S: 'static>(stream: &S) -> io::Result<Option<IpAddr>> {
    let stream = (stream as &dyn Any).downcast_ref::<TcpStream>();
    stream.map(|stream| stream.peer_addr().map(|address| address.ip())).transpose()
}

/// Refuses a connection to another server. Otherwise returns the callback to validate the certificate with, which is
/// never the one that accepts whatever certificate the redirecting server reported.
pub(crate) async fn check(
    endpoint: &str,
    peer: Option<IpAddr>,
    callback: CertificateValidationCallback,
) -> io::Result<CertificateValidationCallback> {
    let allowed = ALLOWED.with_borrow(|allowed| {
        allowed.as_ref().map(|allowed| (allowed.endpoint.clone(), Arc::clone(&allowed.callback), allowed.address))
    });
    let Some((name, callback, first)) = allowed else {
        return Ok(callback);
    };
    let other = |target: String| io::Error::other(OtherEndpoint(target));
    if !name.eq_ignore_ascii_case(endpoint) {
        return Err(other(endpoint.to_owned()));
    }
    let Some(peer) = peer else {
        return Err(other(endpoint.to_owned()));
    };
    match first {
        None => ALLOWED.with_borrow_mut(|allowed| {
            if let Some(allowed) = allowed {
                allowed.address = Some(peer);
            }
        }),
        Some(first) if first == peer => {}
        // A redirection can keep the name and bring its own address, which is fine only if the name has it as well.
        Some(_) => {
            let is_known = tokio::net::lookup_host(&name).await.is_ok_and(|mut known| known.any(|known| known.ip() == peer));
            if !is_known {
                return Err(other(peer.to_string()));
            }
        }
    }
    Ok(callback)
}
