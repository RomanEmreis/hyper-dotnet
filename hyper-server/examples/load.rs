//! Tiny keep-alive HTTP/1.1 load generator (no deps) for smoke/perf checks.
//!
//!   cargo run --release --example load -- 127.0.0.1:5080 /hello/world 64 10
//!                                          addr          path         conns secs
//!   cargo run --release --example load -- 127.0.0.1:5080 / 2000 30 idle
//!       opens `conns` connections, sends one request on each and keeps them idle for `secs`.
//!
//! Last line of output is machine readable: `RESULT rps=... p50_us=... ...`.

use std::{
    io::{Read, Write},
    net::TcpStream,
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering::Relaxed},
        Arc,
    },
    thread,
    time::{Duration, Instant},
};

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let addr = args.get(1).cloned().unwrap_or_else(|| "127.0.0.1:5080".into());
    let path = args.get(2).cloned().unwrap_or_else(|| "/".into());
    let conns: usize = args.get(3).and_then(|s| s.parse().ok()).unwrap_or(64);
    let secs: u64 = args.get(4).and_then(|s| s.parse().ok()).unwrap_or(10);
    let req = format!("GET {path} HTTP/1.1\r\nHost: localhost\r\nAccept: */*\r\n\r\n").into_bytes();

    if args.get(5).map(String::as_str) == Some("idle") {
        return idle(&addr, &req, conns, secs);
    }

    let errors = Arc::new(AtomicU64::new(0));
    let stop = Arc::new(AtomicBool::new(false));

    let start = Instant::now();
    let threads: Vec<_> = (0..conns)
        .map(|_| {
            let (addr, req, errors, stop) = (addr.clone(), req.clone(), errors.clone(), stop.clone());
            thread::spawn(move || {
                let mut buf = vec![0u8; 64 * 1024];
                let mut lat_us: Vec<u32> = Vec::with_capacity(1 << 20);
                while !stop.load(Relaxed) {
                    let Ok(mut s) = TcpStream::connect(&addr) else {
                        errors.fetch_add(1, Relaxed);
                        thread::sleep(Duration::from_millis(10));
                        continue;
                    };
                    let _ = s.set_nodelay(true);
                    let _ = s.set_read_timeout(Some(Duration::from_secs(5)));
                    while !stop.load(Relaxed) {
                        let t = Instant::now();
                        match roundtrip(&mut s, &req, &mut buf) {
                            Ok(200) => lat_us.push(t.elapsed().as_micros().min(u32::MAX as u128) as u32),
                            _ => {
                                errors.fetch_add(1, Relaxed);
                                break; // reconnect
                            }
                        }
                    }
                }
                lat_us
            })
        })
        .collect();

    thread::sleep(Duration::from_secs(secs));
    stop.store(true, Relaxed);
    let mut lat: Vec<u32> = threads.into_iter().flat_map(|t| t.join().unwrap_or_default()).collect();
    let el = start.elapsed().as_secs_f64();
    lat.sort_unstable();
    let pct = |p: f64| lat.get(((lat.len() as f64 * p) as usize).min(lat.len().saturating_sub(1))).copied().unwrap_or(0);
    let (n, err) = (lat.len(), errors.load(Relaxed));
    println!(
        "{addr}{path}: {conns} conns, {n} ok, {err} errors, {:.0} req/s, p50 {} us, p99 {} us, p99.9 {} us, max {} us",
        n as f64 / el, pct(0.50), pct(0.99), pct(0.999), lat.last().copied().unwrap_or(0)
    );
    println!(
        "RESULT requests={n} errors={err} rps={:.0} p50_us={} p99_us={} p999_us={} max_us={}",
        n as f64 / el, pct(0.50), pct(0.99), pct(0.999), lat.last().copied().unwrap_or(0)
    );
}

/// Opens `conns` keep-alive connections, does one request on each, then holds them.
fn idle(addr: &str, req: &[u8], conns: usize, secs: u64) {
    let mut buf = vec![0u8; 64 * 1024];
    let mut held = Vec::with_capacity(conns);
    let mut errors = 0;
    for _ in 0..conns {
        match TcpStream::connect(addr).map(|mut s| roundtrip(&mut s, req, &mut buf).map(|_| s)) {
            Ok(Ok(s)) => held.push(s),
            _ => errors += 1,
        }
    }
    println!("RESULT idle_open={} errors={errors}", held.len());
    thread::sleep(Duration::from_secs(secs));
}

fn roundtrip(s: &mut TcpStream, req: &[u8], buf: &mut [u8]) -> std::io::Result<u16> {
    s.write_all(req)?;
    let mut n = 0;
    let head_end = loop {
        let r = s.read(&mut buf[n..])?;
        if r == 0 {
            return Err(std::io::ErrorKind::UnexpectedEof.into());
        }
        n += r;
        if let Some(h) = find(&buf[..n], b"\r\n\r\n") {
            break h + 4;
        }
    };
    let status = std::str::from_utf8(&buf[9..12]).ok().and_then(|s| s.parse().ok()).unwrap_or(0);
    let head = to_lower(&buf[..head_end]);
    if let Some(i) = find(&head, b"content-length:") {
        let cl = head[i + 15..].iter().skip_while(|b| **b == b' ').take_while(|b| b.is_ascii_digit())
            .fold(0usize, |a, b| a * 10 + (b - b'0') as usize);
        while n < head_end + cl {
            let r = s.read(&mut buf[n..])?;
            if r == 0 {
                return Err(std::io::ErrorKind::UnexpectedEof.into());
            }
            n += r;
        }
    } else if find(&head, b"transfer-encoding: chunked").is_some() {
        // Good enough for small responses: read until the terminating chunk.
        while find(&buf[head_end..n], b"0\r\n\r\n").is_none() {
            let r = s.read(&mut buf[n..])?;
            if r == 0 {
                return Err(std::io::ErrorKind::UnexpectedEof.into());
            }
            n += r;
        }
    }
    Ok(status)
}

fn find(h: &[u8], n: &[u8]) -> Option<usize> {
    h.windows(n.len()).position(|w| w == n)
}

fn to_lower(b: &[u8]) -> Vec<u8> {
    b.iter().map(u8::to_ascii_lowercase).collect()
}
