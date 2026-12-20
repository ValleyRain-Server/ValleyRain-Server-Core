//! 精简版 Textm 的插件占位模块。
//!
//! 原版使用内嵌 Boa JS 引擎运行插件；精简版移除了 Boa 与脚本插件运行时，
//! 只保留界面状态所需的类型与空实现，确保基础文本编辑功能零第三方依赖。

use std::path::{Path, PathBuf};

use crate::core::language::Language;
use crate::extension::Extension;
use crate::render::grid::Color;

#[derive(Clone, Default)]
pub struct HostContext {
    pub workspace: PathBuf,
    pub roots: Vec<PathBuf>,
    pub active_path: Option<PathBuf>,
    pub active_text: String,
    pub active_language: String,
    pub active_line: usize,
    pub active_character: usize,
    pub active_version: u64,
    pub eol: u8,
    pub sel_start_line: usize,
    pub sel_start_character: usize,
    pub sel_end_line: usize,
    pub sel_end_character: usize,
}

#[derive(Clone, Debug)]
pub struct PluginProblem {
    pub path: PathBuf,
    pub message: String,
    pub severity: u8,
    pub line: usize,
    pub character: usize,
    pub source: String,
}

#[derive(Clone, Debug)]
pub struct PluginEdit {
    pub start_line: usize,
    pub start_char: usize,
    pub end_line: usize,
    pub end_char: usize,
    pub new_text: String,
}

#[derive(Clone, Debug)]
pub struct PluginDecoration {
    pub id: i64,
    pub path: PathBuf,
    pub line: usize,
    pub start: usize,
    pub end: usize,
    pub fg: Option<Color>,
    pub bg: Option<Color>,
    pub underline: bool,
}

#[derive(Clone, Debug)]
pub enum Request {
    Message {
        level: u8,
        text: String,
    },
    Output(String),
    Status(String),
    StatusItem {
        id: String,
        text: String,
        command: String,
    },
    RemoveStatusItem(String),
    Keybinding {
        key: String,
        command: String,
    },
    MenuItem {
        title: String,
        command: String,
    },
    Setting {
        key: String,
        value: String,
        scope: String,
    },
    Decorate(PluginDecoration),
    ClearDecorations {
        path: Option<PathBuf>,
        id: Option<i64>,
    },
    Problems {
        path: Option<PathBuf>,
        items: Vec<PluginProblem>,
    },
    QuickPick {
        id: i64,
        items: Vec<(String, String, String)>,
        placeholder: String,
    },
    InputBox {
        id: i64,
        prompt: String,
        value: String,
    },
    ApplyEdits {
        path: PathBuf,
        edits: Vec<PluginEdit>,
    },
    OpenDocument(PathBuf),
    ShowDocument {
        path: PathBuf,
        line: usize,
        column: usize,
    },
    SaveDocument(PathBuf),
    Terminal(String),
    Panel {
        title: String,
        text: String,
    },
    CommandRegistered(String),
    Log(String),
}

#[derive(Clone, Debug)]
pub struct PluginPackage {
    pub name: String,
    pub version: String,
    pub dir: PathBuf,
    pub main: PathBuf,
    pub manifest: String,
    pub commands: Vec<(String, String)>,
    pub activation: Vec<String>,
}

pub struct PluginHost {
    pub packages: Vec<PluginPackage>,
    pub commands: Vec<(String, String, String)>,
    pub errors: Vec<String>,
    pub output: Vec<String>,
    pub problems: Vec<PluginProblem>,
    pub status: String,
    pub panels: Vec<(String, String)>,
    context: Option<HostContext>,
}

impl Default for PluginHost {
    fn default() -> Self {
        PluginHost::new()
    }
}

impl PluginHost {
    pub fn new() -> PluginHost {
        PluginHost {
            packages: Vec::new(),
            commands: Vec::new(),
            errors: Vec::new(),
            output: Vec::new(),
            problems: Vec::new(),
            status: String::new(),
            panels: Vec::new(),
            context: None,
        }
    }

    pub fn is_running(&self) -> bool {
        self.context.is_some()
    }

    pub fn reload_from(&mut self, extensions: &[Extension]) {
        self.packages.clear();
        self.commands.clear();
        for ext in extensions {
            if !ext.enabled {
                continue;
            }
            let Some(main) = ext.main.clone() else {
                continue;
            };
            let manifest = std::fs::read_to_string(ext.dir.join("textm.json")).unwrap_or_default();
            let commands: Vec<(String, String)> = ext
                .script_commands()
                .iter()
                .map(|command| (command.id.clone(), command.title.clone()))
                .collect();
            for (id, title) in &commands {
                self.commands
                    .push((id.clone(), title.clone(), ext.name.clone()));
            }
            self.packages.push(PluginPackage {
                name: ext.name.clone(),
                version: ext.version.clone(),
                dir: ext.dir.clone(),
                main,
                manifest,
                commands,
                activation: ext.activation.clone(),
            });
        }
    }

    pub fn set_context(&mut self, context: HostContext) {
        self.context = Some(context);
    }

    pub fn start(&mut self) -> Result<(), String> {
        Err("精简版 Textm 未包含插件脚本引擎".into())
    }

    pub fn execute(&mut self, _command: &str, _args_json: &str) -> Result<(), String> {
        Err("精简版 Textm 未包含插件脚本引擎".into())
    }

    pub fn fire_event(&mut self, _name: &str, _payload_json: &str) {}

    pub fn tick(&mut self) {}

    pub fn resolve(&mut self, _id: i64, _value_json: &str) -> Result<(), String> {
        Err("精简版 Textm 未包含插件脚本引擎".into())
    }

    pub fn drain_requests(&mut self) -> Vec<Request> {
        Vec::new()
    }

    pub fn shutdown(&mut self) {
        self.context = None;
        self.status.clear();
        self.problems.clear();
    }

    pub fn push_output(&mut self, text: impl Into<String>) {
        self.output.push(text.into());
        if self.output.len() > 4000 {
            self.output.drain(0..1000);
        }
    }
}

pub fn language_id(path: &Path) -> String {
    match Language::from_path(path) {
        Language::Plain => "plaintext",
        Language::Rust => "rust",
        Language::C => "c",
        Language::Cpp => "cpp",
        Language::CSharp => "csharp",
        Language::Java => "java",
        Language::Go => "go",
        Language::Python => "python",
        Language::JavaScript => "javascript",
        Language::TypeScript => "typescript",
        Language::Json => "json",
        Language::Html => "html",
        Language::Xml => "xml",
        Language::Css => "css",
        Language::Markdown => "markdown",
        Language::Sql => "sql",
        Language::Yaml => "yaml",
        Language::Toml => "toml",
        Language::Ini => "ini",
        Language::PowerShell => "powershell",
        Language::Batch => "bat",
        Language::Shell => "shellscript",
        Language::Lua => "lua",
        Language::Php => "php",
        Language::Makefile => "makefile",
        Language::Diff => "diff",
        Language::Custom(_) => "plaintext",
    }
    .to_string()
}
