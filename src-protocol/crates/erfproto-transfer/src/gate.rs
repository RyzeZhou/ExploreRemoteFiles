//! 逐目录删除门与调度（草案 §15.1 —— **该节仍是待用户确认的提议**，这里按提议实现）。
//! 安全不变量：源侧扫描不完整的目录，绝不在其对应目标目录里删；不完整向上传播到祖先。
//! 加性动作边比边传（扫出一个目录就喂进来），删除按目录收敛，不必等全树。
use std::collections::{BTreeMap, VecDeque};

use erfproto_state::ledger::parent_dir;
use erfproto_wire::frame::status;

use crate::engine::Action;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct DirStatus {
    pub scan_complete: bool,
    pub additive_pending: usize,
    pub additive_failed: usize,
}

#[derive(Debug, Clone, Default)]
pub struct DirGate {
    dirs: BTreeMap<String, DirStatus>,
}

impl DirGate {
    pub fn new() -> Self {
        Self::default()
    }

    fn entry(&mut self, dir: &str) -> &mut DirStatus {
        self.dirs.entry(dir.to_string()).or_default()
    }

    /// 登记某目录的源侧扫描结果。不完整 → 该目录**及所有祖先**都标不完整（IsComplete 向上传播）。
    pub fn set_scan(&mut self, dir: &str, complete: bool) {
        self.entry(dir).scan_complete = complete;
        if !complete {
            let mut cur = dir.to_string();
            while !cur.is_empty() {
                self.entry(&cur).scan_complete = false;
                cur = parent_dir(&cur).to_string();
            }
            self.entry("").scan_complete = false;
        }
    }

    /// 未登记＝没扫过＝不完整。保守方向：宁可挡住删除，不可误删。
    pub fn scan_complete(&self, dir: &str) -> bool {
        self.dirs.get(dir).map(|s| s.scan_complete).unwrap_or(false)
    }

    pub fn push_additive(&mut self, dir: &str) {
        self.entry(dir).additive_pending += 1;
    }

    pub fn note_additive(&mut self, dir: &str, code: u16) {
        let e = self.entry(dir);
        e.additive_pending = e.additive_pending.saturating_sub(1);
        if code != status::OK {
            e.additive_failed += 1;
        }
    }

    pub fn status(&self, dir: &str) -> DirStatus {
        self.dirs.get(dir).cloned().unwrap_or_default()
    }

    pub fn may_delete(&self, dir: &str) -> bool {
        self.blocked_reason(dir).is_none()
    }

    pub fn blocked_reason(&self, dir: &str) -> Option<String> {
        let s = self.status(dir);
        if !s.scan_complete {
            return Some(format!("目录 '{dir}' 源侧扫描不完整（或未登记）"));
        }
        if s.additive_pending > 0 {
            return Some(format!("目录 '{dir}' 还有 {} 个加性动作未收尾", s.additive_pending));
        }
        if s.additive_failed > 0 {
            return Some(format!("目录 '{dir}' 有 {} 个加性动作失败", s.additive_failed));
        }
        None
    }
}

/// 动作流调度：加性动作 FIFO 立即放行；删除只在门开时放行，否则留到最后如实报告为跳过。
/// 引擎不关心「上传/下载/同步」——它只从这里取动作执行（草案 §15）。
#[derive(Debug, Default)]
pub struct Scheduler {
    pub gate: DirGate,
    additive: VecDeque<Action>,
    deletes: Vec<Action>,
}

impl Scheduler {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn push(&mut self, a: Action) {
        match a {
            Action::Delete { .. } => self.deletes.push(a),
            other => {
                self.gate.push_additive(parent_dir(other.path()));
                self.additive.push_back(other);
            }
        }
    }

    pub fn extend(&mut self, actions: impl IntoIterator<Item = Action>) {
        for a in actions {
            self.push(a);
        }
    }

    /// 取下一个可执行动作。加性优先；删除要等该目录门开。
    pub fn next(&mut self) -> Option<Action> {
        if let Some(a) = self.additive.pop_front() {
            return Some(a);
        }
        let pos = self.deletes.iter().position(|a| self.gate.may_delete(parent_dir(a.path())))?;
        Some(self.deletes.remove(pos))
    }

    pub fn note_result(&mut self, path: &str, code: u16) {
        self.gate.note_additive(parent_dir(path), code);
    }

    pub fn pending(&self) -> usize {
        self.additive.len() + self.deletes.len()
    }

    /// 收尾时仍被挡的删除：必须可见地报告为跳过，绝不静默丢掉（草案 §9）。
    pub fn blocked_deletes(&self) -> Vec<(String, String)> {
        self.deletes
            .iter()
            .map(|a| {
                let p = a.path().to_string();
                let why = self.gate.blocked_reason(parent_dir(&p)).unwrap_or_else(|| "门未开".into());
                (p, why)
            })
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unregistered_dir_blocks_delete() {
        let g = DirGate::new();
        assert!(!g.may_delete("d"), "没登记＝没扫过＝不许删");
        assert!(g.blocked_reason("d").unwrap().contains("不完整"));
    }

    #[test]
    fn incomplete_propagates_to_ancestors() {
        let mut g = DirGate::new();
        g.set_scan("", true);
        g.set_scan("a", true);
        g.set_scan("a/b", true);
        assert!(g.may_delete("a/b"));
        g.set_scan("a/b/c", false);
        assert!(!g.scan_complete("a/b/c"));
        assert!(!g.scan_complete("a/b"), "不完整向上传播");
        assert!(!g.scan_complete("a"));
        assert!(!g.scan_complete(""));
    }

    #[test]
    fn additive_failure_blocks_only_its_dir() {
        let mut g = DirGate::new();
        g.set_scan("d", true);
        g.set_scan("e", true);
        g.push_additive("d");
        assert!(!g.may_delete("d"), "还有加性动作没收尾");
        g.note_additive("d", status::CHECKSUM);
        assert!(!g.may_delete("d"), "失败也挡");
        assert!(g.may_delete("e"), "邻目录不受影响");
    }

    #[test]
    fn scheduler_defers_delete_until_gate_opens() {
        let mut s = Scheduler::new();
        s.push(Action::Delete { path: "d/gone".into(), precondition: None });
        s.push(Action::Mkdir { path: "d".into(), mode: 0o755 });
        // 加性先走，删除被挡
        assert!(matches!(s.next(), Some(Action::Mkdir { .. })));
        s.note_result("d", status::OK);
        assert!(s.next().is_none(), "扫描未登记，删除仍被挡");
        assert_eq!(s.blocked_deletes().len(), 1);
        s.gate.set_scan("d", true);
        assert!(matches!(s.next(), Some(Action::Delete { .. })));
        assert!(s.blocked_deletes().is_empty());
    }
}