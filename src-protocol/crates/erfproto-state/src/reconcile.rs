//! 重连对账（草案 §6.3 / §6.4）：客户端 manifest ↔ 服务端账本 → **双方一致的已完成集** → 只补缺块。
//! 原则：只有两侧都确认、且块哈希相同的块才算完成。任一侧说了不算——这才叫对账，不是取并集。
use std::collections::BTreeMap;

use erfproto_wire::action::{parse_hash, ActionView};

use crate::bitmap::{block_count, Bitmap};
use crate::manifest::{EntryState, ManifestEntry};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReconciledEntry {
    pub path: String,
    pub action_id: u64,
    pub block_size: u32,
    pub block_count: u32,
    /// 双方一致确认的块。
    pub agreed: Bitmap,
    /// 需要补传的块（含冲突块）。
    pub missing: Vec<u32>,
    /// 两侧都标完成但哈希不同：必须重传，绝不能当已完成。
    pub conflicts: Vec<u32>,
    pub complete: bool,
    /// 服务端已改名落定（committed）：文件已在目标位置，不必再补块。
    pub landed: bool,
    pub temp_name: Option<String>,
    pub temp_len: u64,
    pub server_state: Option<String>,
    pub client_state: EntryState,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Reconciled {
    pub entries: Vec<ReconciledEntry>,
    /// 双方一致已完成集（路径）。
    pub completed: Vec<String>,
    /// 客户端有、服务端账本没有：需重新 WRITE_OPEN，服务端从磁盘临时文件重建位图。
    pub client_only: Vec<String>,
    /// 服务端有、客户端 manifest 没有：客户端状态丢了，可从服务端账本恢复。
    pub server_only: Vec<u64>,
}

pub fn reconcile(client: &[ManifestEntry], server: &[ActionView]) -> Reconciled {
    let by_action: BTreeMap<u64, &ActionView> = server.iter().map(|v| (v.action_id, v)).collect();
    let client_ids: BTreeMap<u64, ()> = client.iter().map(|e| (e.action_id, ())).collect();
    let mut out = Reconciled::default();

    for e in client {
        let n = block_count(e.size, e.block_size);
        let view = by_action.get(&e.action_id).filter(|v| v.path == e.path);
        let mut r = ReconciledEntry {
            path: e.path.clone(),
            action_id: e.action_id,
            block_size: e.block_size,
            block_count: n,
            agreed: Bitmap::new(n),
            missing: Vec::new(),
            conflicts: Vec::new(),
            complete: false,
            landed: false,
            temp_name: e.temp_name.clone(),
            temp_len: 0,
            server_state: None,
            client_state: e.state,
        };

        let Some(v) = view else {
            // 服务端无记录：客户端说了不算，全部块待补（调用方可先 VERIFY 确认是否已落定）。
            r.missing = (0..n).collect();
            out.client_only.push(e.path.clone());
            out.entries.push(r);
            continue;
        };

        r.server_state = Some(v.state.clone());
        r.temp_len = v.temp_len;
        if r.temp_name.is_none() && !v.temp_name.is_empty() {
            r.temp_name = Some(v.temp_name.clone());
        }
        r.landed = v.state == "committed";

        // 块大小不一致 → 两侧位图无法对齐，保守整文件重传。
        if v.block_size != e.block_size || e.block_hashes.len() != n as usize {
            r.missing = (0..n).collect();
            out.entries.push(r);
            continue;
        }

        let srv_bitmap = Bitmap::from_indices(n, &v.received);
        let mut srv_hashes: BTreeMap<u32, u64> = BTreeMap::new();
        for (i, hex) in v.received.iter().zip(v.block_hashes.iter()) {
            if let Ok(h) = parse_hash(hex) {
                srv_hashes.insert(*i, h);
            }
        }

        if r.landed {
            // 已落定：以服务端账本为准，块全部视为完成。
            r.agreed = Bitmap::full(n);
        } else {
            for i in 0..n {
                let c_done = e.done.test(i);
                let s_done = srv_bitmap.test(i);
                if c_done && s_done {
                    match (e.block_hashes.get(i as usize), srv_hashes.get(&i)) {
                        (Some(ch), Some(sh)) if ch == sh => r.agreed.set(i),
                        _ => r.conflicts.push(i),
                    }
                }
            }
            r.missing = (0..n).filter(|i| !r.agreed.test(*i)).collect();
        }

        r.complete = r.landed || (r.conflicts.is_empty() && r.agreed.is_complete());
        if r.complete {
            out.completed.push(e.path.clone());
        }
        out.entries.push(r);
    }

    for v in server {
        if !client_ids.contains_key(&v.action_id) {
            out.server_only.push(v.action_id);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use erfproto_wire::action::hash_hex;

    fn entry(path: &str, aid: u64, hashes: &[u64], done: &[u32]) -> ManifestEntry {
        let bs = 128u32;
        let mut e = ManifestEntry::new(path, aid, hashes.len() as u64 * bs as u64, 0, bs, hashes.to_vec());
        for &i in done {
            e.done.set(i);
        }
        e
    }

    fn view(path: &str, aid: u64, hashes: &[(u32, u64)], state: &str) -> ActionView {
        ActionView {
            action_id: aid,
            path: path.into(),
            temp_name: format!(".erf-part-00000000-{aid:08x}"),
            temp_len: 0,
            block_size: 128,
            received: hashes.iter().map(|(i, _)| *i).collect(),
            block_hashes: hashes.iter().map(|(_, h)| hash_hex(*h)).collect(),
            state: state.into(),
            code: Some(0),
        }
    }

    #[test]
    fn agreed_requires_both_sides() {
        // 客户端认为 0,1 完成；服务端只收到 1,2 → 一致集只有 1。
        let c = vec![entry("a", 1, &[10, 20, 30], &[0, 1])];
        let s = vec![view("a", 1, &[(1, 20), (2, 30)], "open")];
        let r = reconcile(&c, &s);
        assert_eq!(r.entries[0].agreed.indices(), vec![1]);
        assert_eq!(r.entries[0].missing, vec![0, 2]);
        assert!(!r.entries[0].complete);
        assert!(r.completed.is_empty());
    }

    #[test]
    fn hash_conflict_forces_retransmit() {
        let c = vec![entry("a", 1, &[10, 20], &[0, 1])];
        let s = vec![view("a", 1, &[(0, 10), (1, 999)], "open")];
        let r = reconcile(&c, &s);
        assert_eq!(r.entries[0].conflicts, vec![1]);
        assert_eq!(r.entries[0].missing, vec![1]);
        assert!(!r.entries[0].complete, "哈希冲突绝不能算完成");
    }

    #[test]
    fn complete_when_both_agree() {
        let c = vec![entry("a", 1, &[10, 20], &[0, 1])];
        let s = vec![view("a", 1, &[(0, 10), (1, 20)], "staged")];
        let r = reconcile(&c, &s);
        assert!(r.entries[0].complete);
        assert_eq!(r.completed, vec!["a"]);
        assert!(r.entries[0].missing.is_empty());
    }

    #[test]
    fn committed_is_landed() {
        let c = vec![entry("a", 1, &[10], &[])]; // 客户端位图丢了
        let s = vec![view("a", 1, &[(0, 10)], "committed")];
        let r = reconcile(&c, &s);
        assert!(r.entries[0].landed && r.entries[0].complete);
        assert_eq!(r.completed, vec!["a"]);
    }

    #[test]
    fn one_side_lost_is_reported_not_assumed() {
        let c = vec![entry("a", 1, &[10, 20], &[0, 1])];
        let r = reconcile(&c, &[]);
        assert_eq!(r.client_only, vec!["a"]);
        assert!(!r.entries[0].complete, "服务端没记录，客户端单方说了不算");
        assert_eq!(r.entries[0].missing, vec![0, 1]);

        let s = vec![view("b", 9, &[(0, 1)], "open")];
        let r2 = reconcile(&[], &s);
        assert_eq!(r2.server_only, vec![9]);
        assert!(r2.completed.is_empty());
    }

    #[test]
    fn block_size_mismatch_retransmits_all() {
        let c = vec![entry("a", 1, &[10, 20], &[0, 1])];
        let mut v = view("a", 1, &[(0, 10), (1, 20)], "open");
        v.block_size = 256;
        let r = reconcile(&c, &[v]);
        assert_eq!(r.entries[0].missing, vec![0, 1]);
        assert!(!r.entries[0].complete);
    }

    #[test]
    fn empty_file_is_complete() {
        let c = vec![ManifestEntry::new("empty", 1, 0, 0, 128, vec![])];
        let s = vec![view("empty", 1, &[], "staged")];
        let r = reconcile(&c, &s);
        assert!(r.entries[0].complete, "0 块＝已完成");
    }
}