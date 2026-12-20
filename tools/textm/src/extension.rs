//! 精简版 Textm：插件清单/扩展系统已移除，仅保留界面兼容用的最小类型。

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use crate::lsp::json::Json;
use crate::task::{Task, TaskKind};
use crate::ui::theme::Theme;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PluginCommand {
    pub id: String,
    pub title: String,
    pub program: Option<String>,
    pub args: Vec<String>,
    pub cwd: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct StatusContribution {
    pub id: String,
    pub text: String,
    pub command: String,
    pub alignment: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct KeyBindingContribution {
    pub key: String,
    pub command: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SettingContribution {
    pub key: String,
    pub title: String,
    pub description: String,
    pub default: String,
    pub scope: String,
}

#[derive(Clone, Debug)]
pub struct Extension {
    pub name: String,
    pub version: String,
    pub description: String,
    pub dir: PathBuf,
    pub source: String,
    pub commands: Vec<PluginCommand>,
    pub main: Option<PathBuf>,
    pub activation: Vec<String>,
    pub themes: Vec<String>,
    pub snippets: Vec<String>,
    pub status_bar: Vec<StatusContribution>,
    pub keybindings: Vec<KeyBindingContribution>,
    pub menu_commands: Vec<String>,
    pub settings: Vec<SettingContribution>,
    pub enabled: bool,
}

impl Extension {
    pub fn display(&self) -> String {
        if self.description.is_empty() {
            self.name.clone()
        } else {
            format!("{} · {}", self.name, self.description)
        }
    }

    pub fn script_commands(&self) -> Vec<&PluginCommand> {
        self.commands
            .iter()
            .filter(|command| command.program.is_none())
            .collect()
    }

    pub fn task(&self, command: &PluginCommand, _workspace: &Path) -> Task {
        Task {
            label: format!("{}：{}", self.name, command.title),
            command: command.program.clone().unwrap_or_default(),
            args: command.args.clone(),
            cwd: None,
            group: false,
            kind: TaskKind::Other,
        }
    }
}

pub fn search_dirs(_user_dir: &Path, _workspace_roots: &[PathBuf]) -> Vec<(PathBuf, String)> {
    Vec::new()
}

pub fn load(_user_dir: &Path, _workspace_roots: &[PathBuf], _disabled: &[String]) -> Vec<Extension> {
    Vec::new()
}

pub fn parse_manifest(_text: &str, _dir: &Path, _source: &str) -> Option<Extension> {
    None
}

pub fn user_settings_path() -> PathBuf {
    PathBuf::new()
}

pub fn workspace_settings_path(_root: &Path) -> PathBuf {
    PathBuf::new()
}

pub fn load_setting_map(_path: &Path) -> BTreeMap<String, String> {
    BTreeMap::new()
}

pub fn write_setting(_path: &Path, _key: &str, _value: &str) -> Result<(), String> {
    Err("精简版 Textm 未包含插件设置".into())
}

pub fn setting_value(_key: &str, _workspace_root: Option<&Path>) -> Option<String> {
    None
}

pub fn set_setting(
    _key: &str,
    _value: &str,
    _scope: &str,
    _workspace_root: Option<&Path>,
) -> Result<(), String> {
    Err("精简版 Textm 未包含插件设置".into())
}

pub fn load_contributions(_extensions: &[Extension]) -> (Vec<Theme>, Vec<(String, String, String)>) {
    (Vec::new(), Vec::new())
}

pub fn register_contributions(_extensions: &[Extension]) -> (Vec<String>, usize) {
    (Vec::new(), 0)
}

pub fn theme_from_json(_value: &Json, _fallback_name: &str) -> Option<Theme> {
    None
}

pub fn snippets_from_json(_value: &Json) -> Vec<(String, String, String)> {
    Vec::new()
}
