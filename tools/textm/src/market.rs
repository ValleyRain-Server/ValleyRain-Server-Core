//! 精简版 Textm：插件市场已移除，仅保留界面兼容用的最小类型。

use std::path::{Path, PathBuf};
use std::sync::mpsc::{channel, Receiver};

#[derive(Clone, Debug)]
pub struct MarketPlugin {
    pub name: String,
    pub title: String,
    pub version: String,
    pub description: String,
    pub author: String,
    pub homepage: String,
    pub download: String,
    pub repo: String,
    pub tags: Vec<String>,
}

impl MarketPlugin {
    pub fn display(&self) -> String {
        if self.title.is_empty() || self.title == self.name {
            self.name.clone()
        } else {
            format!("{} ({})", self.title, self.name)
        }
    }
}

pub fn parse_index(_text: &str) -> Vec<MarketPlugin> {
    Vec::new()
}

pub fn download_url(_spec: &str) -> Option<String> {
    None
}

pub fn fetch_text(_source: &str) -> Result<String, String> {
    Err("精简版 Textm 未包含插件市场".into())
}

pub fn install_from_url(_spec: &str, _plugins_dir: &Path) -> Result<String, String> {
    Err("精简版 Textm 未包含插件市场".into())
}

pub fn install_zip_file(_path: &Path, _plugins_dir: &Path) -> Result<String, String> {
    Err("精简版 Textm 未包含插件市场".into())
}

pub fn download(_url: &str, _dest: &Path) -> Result<(), String> {
    Err("精简版 Textm 未包含插件市场".into())
}

pub fn version_newer(candidate: &str, current: &str) -> bool {
    candidate > current && candidate != current
}

pub fn save_cache(_plugins: &[MarketPlugin]) {}

pub fn load_cache() -> Vec<MarketPlugin> {
    Vec::new()
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum JobKind {
    Market,
    Install,
}

pub enum JobResult {
    Installed(String),
    Market(Vec<MarketPlugin>),
}

pub struct Job {
    pub label: String,
    pub kind: JobKind,
    pub rx: Receiver<Result<JobResult, String>>,
}

pub fn spawn_market(_url: String) -> Job {
    let (tx, rx) = channel();
    let _ = tx.send(Err("精简版 Textm 未包含插件市场".into()));
    Job {
        label: "插件市场已精简".into(),
        kind: JobKind::Market,
        rx,
    }
}

pub fn spawn_install(_url: String, _plugins_dir: PathBuf) -> Job {
    let (tx, rx) = channel();
    let _ = tx.send(Err("精简版 Textm 未包含插件市场".into()));
    Job {
        label: "插件安装已精简".into(),
        kind: JobKind::Install,
        rx,
    }
}
