//! 精简版 Textm：调试器（DAP）已移除，仅保留界面兼容用的最小状态。

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use crate::lsp::json::Json;

#[derive(Clone, Debug)]
pub struct LaunchConfig {
    pub name: String,
    pub kind: String,
    pub request: String,
    pub raw: Json,
    pub root: Option<PathBuf>,
}

pub fn load_launch_configs(_root: &Path) -> Vec<LaunchConfig> {
    Vec::new()
}

pub fn parse_launch(_value: &Json) -> Vec<LaunchConfig> {
    Vec::new()
}

pub fn adapter_for(_kind: &str, _custom: &HashMap<String, String>) -> Option<String> {
    None
}

pub fn expand(text: &str, _root: &Path, _file: Option<&Path>) -> String {
    text.to_string()
}

pub fn split_command(line: &str) -> (String, Vec<String>) {
    let mut parts = line.split_whitespace();
    let program = parts.next().unwrap_or("").to_string();
    (program, parts.map(str::to_string).collect())
}

pub fn normalize(path: &Path) -> PathBuf {
    path.to_path_buf()
}

pub fn prepare_launch(_config: &LaunchConfig, _workspace: &Path, _file: Option<&Path>) -> Json {
    Json::Null
}

pub struct DapClient {
    pub adapter: String,
}

impl DapClient {
    pub fn drain(&self) -> Vec<Json> {
        Vec::new()
    }

    pub fn is_alive(&self) -> bool {
        false
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Frame {
    pub id: i64,
    pub name: String,
    pub line: usize,
    pub path: Option<PathBuf>,
}

#[derive(Clone, Debug)]
pub struct ScopeNode {
    pub name: String,
    pub reference: i64,
}

#[derive(Clone, Debug)]
pub struct VarNode {
    pub name: String,
    pub value: String,
    pub kind: String,
    pub reference: i64,
}

pub struct DebugState {
    pub configs: Vec<LaunchConfig>,
    pub breakpoints: BTreeMap<PathBuf, BTreeSet<usize>>,
    pub breakpoint_conditions: BTreeMap<PathBuf, BTreeMap<usize, String>>,
    pub breakpoint_logs: BTreeMap<PathBuf, BTreeMap<usize, String>>,
    pub client: Option<DapClient>,
    pub status: String,
    pub running: bool,
    pub stopped: bool,
    pub thread: Option<i64>,
    pub frames: Vec<Frame>,
    pub scopes: Vec<ScopeNode>,
    pub variable_children: HashMap<i64, Vec<VarNode>>,
    pub expanded: std::collections::HashSet<i64>,
    pub watches: Vec<String>,
    pub watch_results: Vec<(String, String)>,
    pub console_history: Vec<String>,
    pub exception_filter: u8,
    pub log: Arc<Mutex<Vec<String>>>,
    pub workspace: PathBuf,
}

impl Default for DebugState {
    fn default() -> Self {
        DebugState::new()
    }
}

impl DebugState {
    pub fn new() -> DebugState {
        DebugState {
            configs: Vec::new(),
            breakpoints: BTreeMap::new(),
            breakpoint_conditions: BTreeMap::new(),
            breakpoint_logs: BTreeMap::new(),
            client: None,
            status: String::new(),
            running: false,
            stopped: false,
            thread: None,
            frames: Vec::new(),
            scopes: Vec::new(),
            variable_children: HashMap::new(),
            expanded: std::collections::HashSet::new(),
            watches: Vec::new(),
            watch_results: Vec::new(),
            console_history: Vec::new(),
            exception_filter: 0,
            log: Arc::new(Mutex::new(Vec::new())),
            workspace: PathBuf::new(),
        }
    }

    pub fn is_active(&self) -> bool {
        false
    }

    pub fn has_breakpoint(&self, _path: &Path, _line: usize) -> bool {
        false
    }

    pub fn toggle_breakpoint(&mut self, _path: &Path, _line: usize) -> bool {
        false
    }

    pub fn breakpoint_kind(&self, _path: &Path, _line: usize) -> u8 {
        0
    }

    pub fn condition_for(&self, _path: &Path, _line: usize) -> String {
        String::new()
    }

    pub fn logpoint_for(&self, _path: &Path, _line: usize) -> String {
        String::new()
    }

    pub fn set_condition(&mut self, _path: &Path, _line: usize, _condition: &str) {}
    pub fn set_logpoint(&mut self, _path: &Path, _line: usize, _message: &str) {}
    pub fn evaluate(&mut self, _expression: &str, _context: &str) {}
    pub fn add_watch(&mut self, _expression: &str) {}
    pub fn clear_watches(&mut self) {}
    pub fn request_watches(&mut self) {}
    pub fn request_variables(&mut self, _reference: i64, _scope: String) {}
    pub fn toggle_expand(&mut self, _reference: i64) {}
    pub fn is_expanded(&self, _reference: i64) -> bool {
        false
    }
    pub fn push_console_history(&mut self, _expression: &str) {}
    pub fn cycle_exception_filter(&mut self) -> &'static str {
        "异常断点：关闭"
    }
    pub fn breakpoint_list(&self) -> Vec<(PathBuf, usize, u8, String)> {
        Vec::new()
    }
    pub fn tail_log(&self, _max: usize) -> Vec<String> {
        Vec::new()
    }
    pub fn push_log(&mut self, _line: impl Into<String>) {}
    pub fn request(&mut self, _command: &str, _args: Json) -> Option<i64> {
        None
    }
    pub fn start(&mut self, _adapter: &str, _workspace: &Path, _raw: Json) {}
    pub fn flush_breakpoints(&mut self) {}
    pub fn ingest(&mut self, _message: &Json) -> Option<(PathBuf, usize)> {
        None
    }
    pub fn continue_run(&mut self) {}
    pub fn single_step(&mut self, _command: &str) {}
    pub fn shutdown(&mut self) {}
    pub fn has_watch(&self, _expression: &str) -> bool {
        false
    }
}
