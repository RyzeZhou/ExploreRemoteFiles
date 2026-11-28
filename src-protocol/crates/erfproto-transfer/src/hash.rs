//! 内容哈希：xxh3-64（纯 Rust，无 C/asm 依赖，本机无 gcc/cl 也能编）。
//! 草案 §7.2 允许 blake3 / xxh3；这里选 xxh3 是环境约束下的取舍。
//! 注意：xxh3 不是密码学哈希——只用于发现传输/存储损坏，不用于对抗恶意篡改。
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::Path;

use xxhash_rust::xxh3::Xxh3;

pub const HASH_CHUNK: usize = 64 * 1024;

pub fn hash_bytes(b: &[u8]) -> u64 {
    xxhash_rust::xxh3::xxh3_64(b)
}

pub fn hash_file(path: &Path) -> io::Result<u64> {
    let mut f = File::open(path)?;
    let mut h = Xxh3::new();
    let mut buf = vec![0u8; HASH_CHUNK];
    loop {
        let n = f.read(&mut buf)?;
        if n == 0 {
            break;
        }
        h.update(&buf[..n]);
    }
    Ok(h.digest())
}

/// 逐块哈希（定长模式）。最后一块可能不足 block_size。
pub fn hash_file_blocks(path: &Path, block_size: u32) -> io::Result<Vec<u64>> {
    let mut f = File::open(path)?;
    let mut out = Vec::new();
    let mut buf = vec![0u8; block_size as usize];
    loop {
        let n = read_full(&mut f, &mut buf)?;
        if n == 0 {
            break;
        }
        out.push(hash_bytes(&buf[..n]));
    }
    Ok(out)
}

pub fn hash_bytes_blocks(data: &[u8], block_size: u32) -> Vec<u64> {
    if block_size == 0 {
        return vec![];
    }
    data.chunks(block_size as usize).map(hash_bytes).collect()
}

/// 读满一块（文件尾可能不足）。返回实际读到的字节数，0＝EOF。
pub fn read_full<R: Read>(r: &mut R, buf: &mut [u8]) -> io::Result<usize> {
    let mut got = 0;
    while got < buf.len() {
        let n = r.read(&mut buf[got..])?;
        if n == 0 {
            break;
        }
        got += n;
    }
    Ok(got)
}

pub fn read_block_at(path: &Path, offset: u64, block_size: u32) -> io::Result<Vec<u8>> {
    let mut f = File::open(path)?;
    f.seek(SeekFrom::Start(offset))?;
    let mut buf = vec![0u8; block_size as usize];
    let n = read_full(&mut f, &mut buf)?;
    buf.truncate(n);
    Ok(buf)
}