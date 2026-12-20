//! 精简版 Textm：任务运行器已移除，仅保留界面兼容用的最小类型。

use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::{Arc, Mutex};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
pub enum TaskKind {
    Build,
    Test,
    Run,
    #[default]
    Other,
}

impl TaskKind {
    pub fn label(self) -> &'static str {
        match self {
            TaskKind::Build => "构建",
            TaskKind::Test => "测试",
            TaskKind::Run => "运行",
            TaskKind::Other => "任务",
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Task {
    pub label: String,
    pub command: String,
    pub args: Vec<String>,
    pub cwd: Option<PathBuf>,
    pub group: bool,
    pub kind: TaskKind,
}

impl Task {
    pub fn command_line(&self) -> String {
        let mut line = self.command.clone();
        for arg in &self.args {
            line.push(' ');
            if arg.contains(' ') || arg.contains('"') {
                line.push('"');
                line.push_str(&arg.replace('"', "\\\""));
                line.push('"');
            } else {
                line.push_str(arg);
            }
        }
        line
    }
}

pub fn load(_root: &Path) -> Vec<Task> {
    Vec::new()
}

pub fn discover(_root: &Path) -> Vec<Task> {
    Vec::new()
}

pub fn load_all(_roots: &[PathBuf]) -> Vec<Task> {
    Vec::new()
}

pub struct TestSummary {
    pub passed: usize,
    pub failed: usize,
    pub skipped: usize,
}

impl TestSummary {
    pub fn line(&self) -> String {
        format!("通过 {} / 失败 {} / 跳过 {}", self.passed, self.failed, self.skipped)
    }
}

pub fn summarize_tests(_lines: &[String]) -> Option<TestSummary> {
    None
}

pub struct TaskRun {
    pub label: String,
    pub kind: TaskKind,
    pub output: Arc<Mutex<Vec<String>>>,
    pub done: Arc<AtomicBool>,
    pub exit: Arc<Mutex<Option<i32>>>,
}

impl TaskRun {
    pub fn start(_task: &Task) -> Result<TaskRun, String> {
        Err("精简版 Textm 未包含任务运行器".into())
    }

    pub fn poll(&mut self) -> bool {
        false
    }

    pub fn stop(&mut self) {}

    pub fn is_running(&self) -> bool {
        false
    }

    pub fn tail(&self, _max: usize) -> Vec<String> {
        Vec::new()
    }

    pub fn exit_code(&self) -> Option<i32> {
        None
    }
}
