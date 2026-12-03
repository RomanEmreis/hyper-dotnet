//! Counts heap allocations made by the Rust side per request.
//!
//!   cargo run --release --example alloc_bench
//!
//! The callback mimics the .NET side: it immediately responds with
//! `content-type: text/plain; charset=utf-8` and a small body.
//! The client uses raw blocking sockets with stack buffers (no allocations
//! in the measured loop), so the numbers are server-side allocations.

use std::{
    alloc::{GlobalAlloc, Layout, System},
    ffi::c_void,
    io::{Read, Write},
    net::TcpStream,
    ptr,
    sync::atomic::{AtomicU64, Ordering::Relaxed},
};

use hyper_server::*;

struct Counting;
static ALLOCS: AtomicU64 = AtomicU64::new(0);
static BYTES: AtomicU64 = AtomicU64::new(0);
static TRACE: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
static SIZES: [AtomicU64; 64] = [const { AtomicU64::new(0) }; 64];
static NSIZES: AtomicU64 = AtomicU64::new(0);
fn trace(n: usize) { if TRACE.load(Relaxed) { let i = NSIZES.fetch_add(1, Relaxed) as usize; if i < 64 { SIZES[i].store(n as u64, Relaxed); } } }

unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, l: Layout) -> *mut u8 {
        ALLOCS.fetch_add(1, Relaxed);
        BYTES.fetch_add(l.size() as u64, Relaxed);
        trace(l.size());
        System.alloc(l)
    }
    unsafe fn dealloc(&self, p: *mut u8, l: Layout) {
        System.dealloc(p, l)
    }
    unsafe fn realloc(&self, p: *mut u8, l: Layout, n: usize) -> *mut u8 {
        ALLOCS.fetch_add(1, Relaxed);
        BYTES.fetch_add(n as u64, Relaxed);
        trace(n + 1_000_000);
        System.realloc(p, l, n)
    }
}

#[global_allocator]
static GLOBAL: Counting = Counting;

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

/// Sends one request and reads exactly one response (Content-Length framed).
fn roundtrip(s: &mut TcpStream, req: &[u8], buf: &mut [u8]) {
    s.write_all(req).unwrap();
    let mut n = 0;
    loop {
        let r = s.read(&mut buf[n..]).unwrap();
        assert!(r > 0, "connection closed");
        n += r;
        if let Some(h) = find(&buf[..n], b"\r\n\r\n") {
            let cl = content_length(&buf[..h]);
            while n < h + 4 + cl {
                n += s.read(&mut buf[n..]).unwrap();
            }
            assert!(buf.starts_with(b"HTTP/1.1 200"));
            return;
        }
    }
}

fn find(h: &[u8], n: &[u8]) -> Option<usize> {
    h.windows(n.len()).position(|w| w == n)
}

fn content_length(head: &[u8]) -> usize {
    let i = find(head, b"content-length: ").expect("content-length") + 16;
    head[i..].iter().take_while(|b| b.is_ascii_digit()).fold(0, |a, b| a * 10 + (b - b'0') as usize)
}

fn measure(name: &str, iters: u64, mut f: impl FnMut()) {
    for _ in 0..1000 {
        f(); // warm-up: buffers grown, caches filled
    }
    let (a0, b0) = (ALLOCS.load(Relaxed), BYTES.load(Relaxed));
    for _ in 0..iters {
        f();
    }
    let (a, b) = (ALLOCS.load(Relaxed) - a0, BYTES.load(Relaxed) - b0);
    println!(
        "{name:<32} {:>6.2} allocs/req {:>8.0} bytes/req",
        a as f64 / iters as f64,
        b as f64 / iters as f64
    );
}

fn main() {
    let addr = b"127.0.0.1:0";
    let mut server = ptr::null_mut();
    let rc = unsafe { hs_start(addr.as_ptr(), addr.len(), Some(on_request), ptr::null_mut(), &mut server) };
    assert_eq!(rc, HS_OK);
    let port = unsafe { hs_local_port(server) };
    let target = ("127.0.0.1", port);
    let mut buf = [0u8; 16 * 1024];

    let get = b"GET /hello/world?x=1 HTTP/1.1\r\nHost: localhost\r\nUser-Agent: bench\r\nAccept: */*\r\n\r\n";
    let mut post = Vec::new();
    post.extend_from_slice(b"POST /greet HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 1024\r\n\r\n");
    post.extend(std::iter::repeat(b'a').take(1024));

    let mut s = TcpStream::connect(target).unwrap();
    s.set_nodelay(true).unwrap();
    measure("keep-alive GET", 20_000, || roundtrip(&mut s, get, &mut buf));
    measure("keep-alive POST 1 KiB", 20_000, || roundtrip(&mut s, &post, &mut buf));
    if std::env::var_os("ALLOC_TRACE").is_some() {
        TRACE.store(true, Relaxed);
        for _ in 0..3 { roundtrip(&mut s, get, &mut buf); }
        TRACE.store(false, Relaxed);
        let n = NSIZES.load(Relaxed).min(64) as usize;
        let v: Vec<u64> = SIZES[..n].iter().map(|x| x.load(Relaxed)).collect();
        println!("allocation sizes over 3 GETs (1_000_000+n = realloc to n): {v:?}");
    }
    drop(s);

    measure("new connection per GET", 2_000, || {
        let mut s = TcpStream::connect(target).unwrap();
        roundtrip(&mut s, get, &mut buf);
    });

    unsafe { hs_stop(server, 1000) };
}
