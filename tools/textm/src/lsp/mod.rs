//! 精简版 Textm：LSP 功能已移除，仅保留空实现以避免界面层改动。

pub mod client;
pub mod json;

use std::collections::HashMap;
use std::path::{Path, PathBuf};

use crate::core::language::Language;

#[derive(Clone, Debug)]
pub struct Diagnostic {
    pub line: usize,
    pub col: usize,
    pub end_line: usize,
    pub end_col: usize,
    pub severity: u8,
    pub message: String,
}

pub struct LspState {
    pub status: String,
}

impl LspState {
    pub fn new() -> LspState {
        LspState {
            status: String::new(),
        }
    }

    pub fn configure(&mut self, _map: &HashMap<String, String>) {}
    pub fn sync(&mut self, _path: &Path, _text: &str) {}
    pub fn shutdown(&mut self) {}
    pub fn poll(&mut self) -> usize {
        0
    }
    pub fn status(&self) -> &str {
        &self.status
    }
    pub fn diagnostics(&self, _path: &Path) -> Vec<Diagnostic> {
        Vec::new()
    }
    pub fn known_languages() -> &'static [Language] {
        &[]
    }
    pub fn command_for(&self, _language: Language) -> String {
        String::new()
    }
    pub fn servers(&self) -> Vec<(Language, String, bool, bool, bool)> {
        Vec::new()
    }
    pub fn take_requests(&self) -> Vec<(usize, json::Json)> {
        Vec::new()
    }
    pub fn respond(&mut self, _index: usize, _id: i64, _result: json::Json) {}
    pub fn all_diagnostics(&self) -> Vec<(PathBuf, Diagnostic)> {
        Vec::new()
    }
    pub fn diagnostic_counts(&self) -> (usize, usize) {
        (0, 0)
    }
    pub fn document_symbols(&mut self, _path: &Path, _text: &str) -> Vec<(usize, usize, String, String)> {
        Vec::new()
    }
    pub fn restart_language(&mut self, _language: Language, _root: &Path) -> Result<(), String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn definition(&mut self, _path: &Path, _line: usize, _col: usize, _text: &str) -> Option<(PathBuf, usize)> {
        None
    }
    pub fn completion_items(
        &mut self,
        _path: Option<&Path>,
        _line: usize,
        _col: usize,
        _text: &str,
    ) -> Vec<client::Completion> {
        Vec::new()
    }
    pub fn hover(&mut self, _path: &Path, _line: usize, _col: usize, _text: &str) -> Option<String> {
        None
    }
    pub fn references(
        &mut self,
        _path: &Path,
        _line: usize,
        _col: usize,
        _text: &str,
    ) -> Vec<(PathBuf, usize, usize)> {
        Vec::new()
    }
    pub fn workspace_symbols(
        &mut self,
        _path: &Path,
        _query: &str,
    ) -> Vec<(PathBuf, usize, usize, String, String)> {
        Vec::new()
    }
    pub fn rename(
        &mut self,
        _path: &Path,
        _line: usize,
        _col: usize,
        _text: &str,
        _new_name: &str,
    ) -> Result<Vec<client::LspEdit>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn formatting(
        &mut self,
        _path: &Path,
        _text: &str,
        _tab_size: usize,
        _use_spaces: bool,
    ) -> Result<Vec<client::LspEdit>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn active_for(&self, _path: &Path) -> bool {
        false
    }
    pub fn signature_help(
        &mut self,
        _path: &Path,
        _line: usize,
        _col: usize,
        _text: &str,
    ) -> Option<client::SignatureHelp> {
        None
    }
    pub fn code_actions(
        &mut self,
        _path: &Path,
        _line: usize,
        _col: usize,
        _text: &str,
        _diagnostics: &[Diagnostic],
    ) -> Result<Vec<client::CodeAction>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn organize_imports(&mut self, _path: &Path, _text: &str) -> Result<Vec<client::LspEdit>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn add_missing_imports(&mut self, _path: &Path, _text: &str) -> Result<Vec<client::LspEdit>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn inlay_hints(&mut self, _path: &Path, _text: &str) -> Vec<client::InlayHint> {
        Vec::new()
    }
    pub fn semantic_tokens(&mut self, _path: &Path, _text: &str) -> Vec<client::SemanticToken> {
        Vec::new()
    }
    pub fn code_lenses(&mut self, _path: &Path, _text: &str) -> Vec<client::CodeLensItem> {
        Vec::new()
    }
    pub fn execute_command(&mut self, _path: &Path, _command: &str, _arguments: json::Json) -> Result<(), String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn call_hierarchy(
        &mut self,
        _path: &Path,
        _line: usize,
        _col: usize,
        _text: &str,
        _incoming: bool,
    ) -> Result<Vec<(PathBuf, usize, usize, String, String)>, String> {
        Err("精简版 Textm 未包含 LSP".into())
    }
    pub fn can_serve(&self, _path: &Path) -> bool {
        false
    }
}
