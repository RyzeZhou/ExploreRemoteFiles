//! 定长块位图（草案 §7.2）。块数 = ceil(size / block_size)；空文件 = 0 块，视为已完成。
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Bitmap {
    len: u32,
    words: Vec<u64>,
}

impl Bitmap {
    pub fn new(len: u32) -> Self {
        Self { len, words: vec![0u64; (len as usize + 63) / 64] }
    }

    pub fn full(len: u32) -> Self {
        let mut b = Self::new(len);
        for i in 0..len {
            b.set(i);
        }
        b
    }

    pub fn from_indices(len: u32, idx: &[u32]) -> Self {
        let mut b = Self::new(len);
        for &i in idx {
            if i < len {
                b.set(i);
            }
        }
        b
    }

    pub fn len(&self) -> u32 {
        self.len
    }

    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    pub fn set(&mut self, i: u32) {
        if i < self.len {
            self.words[i as usize / 64] |= 1u64 << (i % 64);
        }
    }

    pub fn clear(&mut self, i: u32) {
        if i < self.len {
            self.words[i as usize / 64] &= !(1u64 << (i % 64));
        }
    }

    pub fn test(&self, i: u32) -> bool {
        i < self.len && (self.words[i as usize / 64] >> (i % 64)) & 1 == 1
    }

    pub fn count(&self) -> u32 {
        self.words.iter().map(|w| w.count_ones()).sum()
    }

    /// 全部块都已确认。0 块（空文件）也算完成。
    pub fn is_complete(&self) -> bool {
        self.count() == self.len
    }

    pub fn indices(&self) -> Vec<u32> {
        (0..self.len).filter(|&i| self.test(i)).collect()
    }

    pub fn missing(&self) -> Vec<u32> {
        (0..self.len).filter(|&i| !self.test(i)).collect()
    }

    /// 交集：只有双方都确认的块才算数（对账用，草案 §6.3）。
    pub fn intersect(&self, other: &Bitmap) -> Bitmap {
        let len = self.len.min(other.len);
        let mut out = Bitmap::new(len);
        for i in 0..len {
            if self.test(i) && other.test(i) {
                out.set(i);
            }
        }
        out
    }
}

/// 块数：向上取整。block_size 为 0 属非法参数，返回 0 让调用方在更上层报错。
pub fn block_count(size: u64, block_size: u32) -> u32 {
    if block_size == 0 {
        return 0;
    }
    ((size + block_size as u64 - 1) / block_size as u64) as u32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bitmap_set_test_count() {
        let mut b = Bitmap::new(130);
        assert!(!b.is_complete());
        b.set(0);
        b.set(63);
        b.set(64);
        b.set(129);
        assert_eq!(b.count(), 4);
        assert!(b.test(63) && b.test(64) && b.test(129));
        assert!(!b.test(1));
        assert_eq!(b.missing().len(), 126);
        b.set(200); // 越界忽略，不 panic
        assert_eq!(b.count(), 4);
    }

    #[test]
    fn bitmap_full_and_empty() {
        assert!(Bitmap::full(70).is_complete());
        assert!(Bitmap::new(0).is_complete(), "空文件 0 块＝已完成");
        assert_eq!(Bitmap::from_indices(5, &[1, 3, 9]).indices(), vec![1, 3]);
    }

    #[test]
    fn bitmap_intersect_takes_both() {
        let a = Bitmap::from_indices(4, &[0, 1, 2]);
        let b = Bitmap::from_indices(4, &[1, 2, 3]);
        assert_eq!(a.intersect(&b).indices(), vec![1, 2]);
    }

    #[test]
    fn block_count_rounds_up() {
        assert_eq!(block_count(0, 128), 0);
        assert_eq!(block_count(128, 128), 1);
        assert_eq!(block_count(129, 128), 2);
        assert_eq!(block_count(10 * 1024 * 1024, 131_072), 80);
    }

    #[test]
    fn bitmap_json_roundtrip() {
        let b = Bitmap::from_indices(100, &[0, 64, 99]);
        let back: Bitmap = serde_json::from_str(&serde_json::to_string(&b).unwrap()).unwrap();
        assert_eq!(b, back);
    }
}