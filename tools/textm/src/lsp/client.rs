//! 精简版 Textm：LSP 客户端已移除，仅保留界面所需的最小类型定义。

use std::path::PathBuf;

use crate::lsp::json::Json;

#[derive(Clone, Debug)]
pub struct SemanticToken {
    pub line: usize,
    pub start: usize,
    pub end: usize,
    pub kind: String,
}

#[derive(Clone, Debug)]
pub struct CodeLensItem {
    pub line: usize,
    pub title: String,
    pub command: String,
    pub arguments: Json,
}

#[derive(Clone, Debug)]
pub struct LspEdit {
    pub path: PathBuf,
    pub start_line: usize,
    pub start_col: usize,
    pub end_line: usize,
    pub end_col: usize,
    pub new_text: String,
}

#[derive(Clone, Debug)]
pub struct SignatureItem {
    pub label: String,
    pub docs: String,
}

#[derive(Clone, Debug)]
pub struct SignatureHelp {
    pub signatures: Vec<SignatureItem>,
    pub active: usize,
    pub parameter: usize,
}

#[derive(Clone, Debug)]
pub struct CodeAction {
    pub title: String,
    pub kind: String,
    pub edits: Vec<LspEdit>,
}

#[derive(Clone, Debug, Default)]
pub struct Completion {
    pub label: String,
    pub detail: String,
    pub insert: String,
    pub snippet: bool,
    pub edits: Vec<LspEdit>,
}

#[derive(Clone, Debug)]
pub struct InlayHint {
    pub line: usize,
    pub col: usize,
    pub label: String,
}

pub fn workspace_edits(_value: &Json) -> Vec<LspEdit> {
    Vec::new()
}
