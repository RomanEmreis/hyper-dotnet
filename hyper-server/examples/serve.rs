//! Pure-Rust baseline: the same hyper server and FFI layer, but the callback
//! answers immediately from Rust (no .NET). Shows the ceiling of the scheme.
//!
//!   cargo run --release --example serve -- 127.0.0.1:5300
//!   HYPER_TLS_CERT=cert.pem HYPER_TLS_KEY=key.pem cargo run --release --example serve -- 127.0.0.1:5300

use std::{ffi::c_void, ptr};

use hyper_server::*;

const BODY: &[u8] = b"Hello, World!"; // same as /plaintext
const CT_NAME: &[u8] = b"Content-Type";
const CT_VALUE: &[u8] = b"text/plain; charset=utf-8";

extern "C" fn on_request(_: *mut c_void, _req: *const HsRequest, responder: *mut HsResponder) {
    let headers = [HsHeader {
        name: HsStr { ptr: CT_NAME.as_ptr(), len: CT_NAME.len() },
        value: HsStr { ptr: CT_VALUE.as_ptr(), len: CT_VALUE.len() },
    }];
    unsafe { hs_respond(responder, 200, headers.as_ptr(), headers.len(), BODY.as_ptr(), BODY.len()) };
}

fn main() {
    let addr = std::env::args().nth(1).unwrap_or_else(|| "127.0.0.1:5300".into());
    // TLS when HYPER_TLS_CERT and HYPER_TLS_KEY point to PEM files.
    let read = |name: &str| std::env::var(name).ok().map(|p| std::fs::read(&p).unwrap_or_else(|e| panic!("{p}: {e}")));
    let (cert, key) = (read("HYPER_TLS_CERT").unwrap_or_default(), read("HYPER_TLS_KEY").unwrap_or_default());
    let options = HsOptions {
        tls_cert_pem: HsStr { ptr: cert.as_ptr(), len: cert.len() },
        tls_key_pem: HsStr { ptr: key.as_ptr(), len: key.len() },
    };
    let mut server = ptr::null_mut();
    let rc = unsafe { hs_start_ex(addr.as_ptr(), addr.len(), &options, Some(on_request), ptr::null_mut(), &mut server) };
    assert_eq!(rc, HS_OK, "hs_start failed");
    println!("listening on {addr}");
    std::thread::park();
}
