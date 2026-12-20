//! 精简版 Textm：Word（.docx）支持已移除，仅保留界面兼容用的最小类型。

use std::path::Path;

#[derive(Clone, Debug, Default)]
pub struct Flags {
    pub bold: bool,
    pub italic: bool,
    pub underline: bool,
}

#[derive(Clone, Copy, Debug)]
pub enum Style {
    Bold,
    Italic,
    Underline,
    ColorNext,
}

impl Flags {
    pub fn toggle(&mut self, style: Style) {
        match style {
            Style::Bold => self.bold = !self.bold,
            Style::Italic => self.italic = !self.italic,
            Style::Underline => self.underline = !self.underline,
            Style::ColorNext => {}
        }
    }
}

#[derive(Clone, Debug)]
pub struct WordDoc;

impl WordDoc {
    pub fn open(_path: &Path) -> Result<WordDoc, String> {
        Err("精简版 Textm 仅支持纯文本文件编辑".into())
    }

    pub fn create() -> WordDoc {
        WordDoc
    }

    pub fn paragraph_count(&self) -> usize {
        0
    }

    pub fn styles(&self) -> Vec<Flags> {
        Vec::new()
    }

    pub fn texts(&self) -> Vec<String> {
        Vec::new()
    }

    pub fn save(&mut self, _path: &Path, _lines: &[String], _styles: &[Flags]) -> Result<(), String> {
        Err("精简版 Textm 仅支持纯文本文件编辑".into())
    }
}
