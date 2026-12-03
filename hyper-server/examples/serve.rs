//! Pure-Rust baseline: the same hyper server and FFI layer, but the callback
//! answers immediately from Rust (no .NET). Shows the ceiling of the scheme.
//!
//!   cargo run --release --example serve -- 127.0.0.1:5300

use std::{ffi::c_void, ptr};

use hyper_server::*;

const BODY: &[u8] = b"Hello World from ASP.NET Core on HyperServer!";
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
    let mut server = ptr::null_mut();
    let rc = unsafe { hs_start(addr.as_ptr(), addr.len(), Some(on_request), ptr::null_mut(), &mut server) };
    assert_eq!(rc, HS_OK, "hs_start failed");
    println!("listening on {addr}");
    std::thread::park();
}
