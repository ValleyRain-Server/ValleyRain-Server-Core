//! 精简版 Textm：远程开发（SSH / SMB）已移除，仅保留界面兼容用的最小类型。

use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};

use crate::task::{Task, TaskKind};

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RemoteHost {
    pub name: String,
    pub user: Option<String>,
    pub host: String,
    pub port: u16,
    pub root: String,
}

impl RemoteHost {
    pub fn parse(name: &str, spec: &str, root: &str) -> Option<RemoteHost> {
        let spec = spec.trim();
        if spec.is_empty() {
            return None;
        }
        let (user, host_port) = match spec.rsplit_once('@') {
            Some((user, rest)) if !user.is_empty() => (Some(user.to_string()), rest),
            _ => (None, spec),
        };
        let (host, port) = match host_port.rsplit_once(':') {
            Some((host, port)) if port.parse::<u16>().is_ok() => {
                (host.to_string(), port.parse().unwrap_or(22))
            }
            _ => (host_port.to_string(), 22),
        };
        if host.is_empty() {
            return None;
        }
        Some(RemoteHost {
            name: name.trim().to_string(),
            user,
            host,
            port: if port == 0 { 22 } else { port },
            root: root.trim().to_string(),
        })
    }

    pub fn target(&self) -> String {
        match &self.user {
            Some(user) => format!("{user}@{}", self.host),
            None => self.host.clone(),
        }
    }

    pub fn ssh_args(&self) -> Vec<String> {
        Vec::new()
    }

    pub fn command_task(&self, _command: &str) -> Task {
        Task {
            label: self.name.clone(),
            command: String::new(),
            args: Vec::new(),
            cwd: None,
            group: false,
            kind: TaskKind::Other,
        }
    }

    pub fn list_dir(&self, _path: &str) -> Result<Vec<RemoteEntry>, String> {
        Err("精简版 Textm 未包含远程功能".into())
    }

    pub fn terminal_command(&self) -> String {
        String::new()
    }

    pub fn download(&self, _remote: &str, _local: &Path) -> Result<(), String> {
        Err("精简版 Textm 未包含远程功能".into())
    }

    pub fn upload(&self, _local: &Path, _remote: &str) -> Result<(), String> {
        Err("精简版 Textm 未包含远程功能".into())
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RemoteEntry {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RemoteNode {
    pub name: String,
    pub path: String,
    pub depth: usize,
    pub is_dir: bool,
    pub expanded: bool,
}

pub fn parse_listing(_root: &str, _text: &str) -> Vec<RemoteEntry> {
    Vec::new()
}

#[derive(Default)]
pub struct RemoteTree {
    pub host: Option<String>,
    pub root: String,
    pub listings: HashMap<String, Vec<RemoteEntry>>,
    pub expanded: HashSet<String>,
    pub entries: Vec<RemoteNode>,
    pub selected: usize,
}

impl RemoteTree {
    pub fn node(&self, index: usize) -> Option<&RemoteNode> {
        self.entries.get(index)
    }
}

pub fn load(remotes: &[(String, String)], roots: &[(String, String)]) -> Vec<RemoteHost> {
    let root_map: HashMap<String, String> = roots.iter().cloned().collect();
    let mut out = Vec::new();
    for (name, spec) in remotes {
        let root = root_map.get(name).map(String::as_str).unwrap_or("");
        if let Some(host) = RemoteHost::parse(name, spec, root) {
            out.push(host);
        }
    }
    out
}

pub fn cache_path(cache_root: &Path, host: &str, remote: &str) -> PathBuf {
    cache_root.join(host).join(remote.trim_start_matches('/'))
}

pub struct RemoteState {
    pub hosts: Vec<RemoteHost>,
    pub active: Option<String>,
    pub mappings: HashMap<PathBuf, (String, String)>,
    pub cache_root: PathBuf,
    pub tree: RemoteTree,
}

impl RemoteState {
    pub fn new(cache_root: PathBuf) -> RemoteState {
        RemoteState {
            hosts: Vec::new(),
            active: None,
            mappings: HashMap::new(),
            cache_root,
            tree: RemoteTree::default(),
        }
    }

    pub fn tree_open(&mut self, _host: &RemoteHost) -> Result<(), String> {
        Err("精简版 Textm 未包含远程功能".into())
    }

    pub fn tree_refresh(&mut self, _host: &RemoteHost) -> Result<(), String> {
        Err("精简版 Textm 未包含远程功能".into())
    }

    pub fn tree_toggle(&mut self, _host: &RemoteHost, _index: usize) -> Result<(), String> {
        Err("精简版 Textm 未包含远程功能".into())
    }

    pub fn reload(&mut self, remotes: &[(String, String)], roots: &[(String, String)]) {
        self.hosts = load(remotes, roots);
        if !self.hosts.iter().any(|h| Some(&h.name) == self.active.as_ref()) {
            self.active = self.hosts.first().map(|h| h.name.clone());
        }
    }

    pub fn host(&self, name: &str) -> Option<&RemoteHost> {
        self.hosts.iter().find(|h| h.name == name)
    }

    pub fn active_host(&self) -> Option<&RemoteHost> {
        let name = self.active.as_ref()?;
        self.host(name)
    }

    pub fn mapping_for(&self, local: &Path) -> Option<(String, String)> {
        self.mappings.get(local).cloned()
    }
}
