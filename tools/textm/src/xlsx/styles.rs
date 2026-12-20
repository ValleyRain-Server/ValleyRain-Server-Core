//! 精简版 Textm：Excel 样式表已移除，仅保留界面兼容用的最小类型。

use std::collections::BTreeMap;

use crate::render::Color;

#[derive(Clone, Debug)]
pub enum FormatAction {
    Bold,
    Italic,
    Underline,
    HAlign(String),
    VAlign(String),
    BorderAll,
    ClearBorder,
    FontSize(f32),
    FontColor(Color),
    Fill(Color),
    ClearFill,
    NumberFormat(String),
    Wrap(bool),
}

#[derive(Clone, Debug, Default)]
pub struct FontDef {
    pub name: String,
    pub size: f32,
    pub bold: bool,
    pub italic: bool,
    pub underline: bool,
    pub strike: bool,
    pub color: Option<Color>,
}

#[derive(Clone, Debug, Default)]
pub struct FillDef {
    pub pattern: String,
    pub fg: Color,
    pub bg: Color,
}

#[derive(Clone, Debug, Default)]
pub struct BorderSide {
    pub style: String,
    pub color: Color,
}

impl BorderSide {
    pub fn visible(&self) -> bool {
        !self.style.is_empty()
    }
}

#[derive(Clone, Debug, Default)]
pub struct BorderDef {
    pub left: BorderSide,
    pub right: BorderSide,
    pub top: BorderSide,
    pub bottom: BorderSide,
}

#[derive(Clone, Debug, Default)]
pub struct Xf {
    pub num_fmt: u32,
    pub font: u32,
    pub fill: u32,
    pub border: u32,
    pub h_align: String,
    pub v_align: String,
    pub wrap: bool,
    pub indent: u8,
}

#[derive(Clone, Debug)]
pub struct ResolvedStyle {
    pub font: FontDef,
    pub fill: Color,
    pub text_color: Color,
    pub num_format: String,
    pub h_align: String,
    pub v_align: String,
    pub wrap: bool,
    pub border: BorderDef,
    pub xf: usize,
}

impl Default for ResolvedStyle {
    fn default() -> Self {
        ResolvedStyle {
            font: FontDef::default(),
            fill: Color::rgb(255, 255, 255),
            text_color: Color::rgb(0, 0, 0),
            num_format: String::new(),
            h_align: String::new(),
            v_align: String::new(),
            wrap: false,
            border: BorderDef::default(),
            xf: 0,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct Styles {
    pub num_formats: BTreeMap<u32, String>,
    pub fonts: Vec<FontDef>,
    pub fills: Vec<FillDef>,
    pub borders: Vec<BorderDef>,
    pub xfs: Vec<Xf>,
}

impl Styles {
    pub fn new() -> Styles {
        Styles::default()
    }

    pub fn resolve(&self, _index: u32) -> ResolvedStyle {
        ResolvedStyle::default()
    }

    pub fn num_format_string(&self, _id: u32) -> String {
        String::new()
    }

    pub fn apply(&mut self, base: u32, _action: &FormatAction) -> u32 {
        base
    }
}

pub fn format_number(_value: f64, _format: &str, _date1904: bool) -> String {
    String::new()
}

pub fn general_number(value: f64) -> String {
    format!("{value}")
}
