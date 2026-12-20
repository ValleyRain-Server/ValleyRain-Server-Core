//! 精简版 Textm：Excel（.xlsx）支持已移除，仅保留界面兼容用的最小类型。

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

pub mod styles;

use styles::Styles;

#[derive(Clone, Debug, Default)]
pub struct Cell {
    pub text: String,
    pub formula: Option<String>,
    pub style: u32,
}

#[derive(Clone, Debug, Default)]
pub enum Value {
    #[default]
    Empty,
    Number(f64),
    Text(String),
    Bool(bool),
    Error(String),
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct MergeRange {
    pub r1: usize,
    pub c1: usize,
    pub r2: usize,
    pub c2: usize,
}

impl MergeRange {
    pub fn new(r1: usize, c1: usize, r2: usize, c2: usize) -> MergeRange {
        MergeRange {
            r1: r1.min(r2),
            c1: c1.min(c2),
            r2: r1.max(r2),
            c2: c1.max(c2),
        }
    }

    pub fn contains(&self, row: usize, col: usize) -> bool {
        row >= self.r1 && row <= self.r2 && col >= self.c1 && col <= self.c2
    }

    pub fn reference(&self) -> String {
        if self.r1 == self.r2 && self.c1 == self.c2 {
            cell_name(self.r1, self.c1)
        } else {
            format!("{}:{}", cell_name(self.r1, self.c1), cell_name(self.r2, self.c2))
        }
    }
}

#[derive(Clone, Debug)]
pub struct Sheet {
    pub name: String,
    pub path: String,
    pub cells: BTreeMap<(usize, usize), Cell>,
    pub max_row: usize,
    pub max_col: usize,
    pub col_widths: Vec<f32>,
    pub row_heights: BTreeMap<usize, f32>,
    pub merges: Vec<MergeRange>,
    pub freeze_rows: usize,
    pub freeze_cols: usize,
    pub auto_filter: Option<MergeRange>,
    pub hidden_rows: BTreeSet<usize>,
    pub hidden_cols: BTreeSet<usize>,
    pub filtered_rows: BTreeSet<usize>,
}

impl Default for Sheet {
    fn default() -> Self {
        Sheet {
            name: "Sheet1".into(),
            path: "xl/worksheets/sheet1.xml".into(),
            cells: BTreeMap::new(),
            max_row: 0,
            max_col: 0,
            col_widths: Vec::new(),
            row_heights: BTreeMap::new(),
            merges: Vec::new(),
            freeze_rows: 0,
            freeze_cols: 0,
            auto_filter: None,
            hidden_rows: BTreeSet::new(),
            hidden_cols: BTreeSet::new(),
            filtered_rows: BTreeSet::new(),
        }
    }
}

impl Sheet {
    pub fn cell(&self, row: usize, col: usize) -> Option<&Cell> {
        self.cells.get(&(row, col))
    }

    pub fn cell_input(&self, row: usize, col: usize) -> String {
        self.cells
            .get(&(row, col))
            .map(|cell| cell.formula.clone().unwrap_or_else(|| cell.text.clone()))
            .unwrap_or_default()
    }

    pub fn col_width(&self, col: usize) -> f32 {
        self.col_widths.get(col).copied().unwrap_or(10.0)
    }

    pub fn row_height(&self, row: usize) -> f32 {
        self.row_heights.get(&row).copied().unwrap_or(18.0)
    }

    pub fn is_hidden(&self, row: usize, col: usize) -> bool {
        self.hidden_rows.contains(&row) || self.hidden_cols.contains(&col)
    }

    pub fn merge_at(&self, row: usize, col: usize) -> Option<&MergeRange> {
        self.merges.iter().find(|range| range.contains(row, col))
    }

    pub fn is_topleft(&self, row: usize, col: usize) -> bool {
        self.merges
            .iter()
            .find(|range| range.contains(row, col))
            .map(|range| range.r1 == row && range.c1 == col)
            .unwrap_or(true)
    }
}

#[derive(Clone, Debug)]
pub struct Workbook {
    pub sheets: Vec<Sheet>,
    pub active: usize,
    pub styles: Styles,
    pub date1904: bool,
}

impl Workbook {
    pub fn open(_path: &Path) -> Result<Workbook, String> {
        Err("精简版 Textm 仅支持纯文本文件编辑".into())
    }

    pub fn create() -> Workbook {
        Workbook {
            sheets: vec![Sheet::default()],
            active: 0,
            styles: Styles::new(),
            date1904: false,
        }
    }

    pub fn sheet_names(&self) -> Vec<&str> {
        self.sheets.iter().map(|sheet| sheet.name.as_str()).collect()
    }

    pub fn sheet_index(&self, name: &str) -> Option<usize> {
        self.sheets.iter().position(|sheet| sheet.name == name)
    }

    pub fn sheet(&self) -> &Sheet {
        &self.sheets[self.active.min(self.sheets.len().saturating_sub(1))]
    }

    pub fn sheet_mut(&mut self) -> &mut Sheet {
        let index = self.active.min(self.sheets.len().saturating_sub(1));
        &mut self.sheets[index]
    }

    pub fn set_active(&mut self, index: usize) {
        if index < self.sheets.len() {
            self.active = index;
        }
    }

    pub fn style_at(&self, _sheet: usize, _row: usize, _col: usize) -> styles::ResolvedStyle {
        styles::ResolvedStyle::default()
    }

    pub fn value(&self, _sheet: usize, _row: usize, _col: usize) -> Value {
        Value::Empty
    }

    pub fn display(&self, _sheet: usize, _row: usize, _col: usize) -> String {
        String::new()
    }

    pub fn set_cell(&mut self, _sheet: usize, _row: usize, _col: usize, _input: &str) {}
    pub fn set_cell_with_style(
        &mut self,
        _sheet: usize,
        _row: usize,
        _col: usize,
        _input: &str,
        _style: u32,
    ) {
    }
    pub fn clear_range(&mut self, _sheet: usize, _range: MergeRange) {}
    pub fn set_range(&mut self, _sheet: usize, _row: usize, _col: usize, _rows: &[Vec<String>]) {}
    pub fn format_range(&mut self, _sheet: usize, _range: MergeRange, _action: styles::FormatAction) {}
    pub fn merge(&mut self, _sheet: usize, _range: MergeRange) {}
    pub fn unmerge(&mut self, _sheet: usize, _row: usize, _col: usize) {}
    pub fn freeze(&mut self, _sheet: usize, _rows: usize, _cols: usize) {}
    pub fn set_filter(&mut self, _sheet: usize, _range: MergeRange, _col: usize, _criteria: &str) {}
    pub fn clear_filter(&mut self, _sheet: usize) {}
    pub fn sort_range(
        &mut self,
        _sheet: usize,
        _range: MergeRange,
        _col: usize,
        _ascending: bool,
        _header: bool,
    ) {
    }
    pub fn add_sheet(&mut self, name: &str) -> Result<usize, String> {
        let mut sheet = Sheet::default();
        sheet.name = name.to_string();
        self.sheets.push(sheet);
        Ok(self.sheets.len() - 1)
    }
    pub fn rename_sheet(&mut self, _index: usize, _name: &str) -> Result<(), String> {
        Ok(())
    }
    pub fn delete_sheet(&mut self, _index: usize) -> Result<(), String> {
        Ok(())
    }
    pub fn insert_rows(&mut self, _sheet: usize, _at: usize, _count: usize) {}
    pub fn delete_rows(&mut self, _sheet: usize, _at: usize, _count: usize) {}
    pub fn insert_cols(&mut self, _sheet: usize, _at: usize, _count: usize) {}
    pub fn delete_cols(&mut self, _sheet: usize, _at: usize, _count: usize) {}
    pub fn undo(&mut self) -> bool {
        false
    }
    pub fn redo(&mut self) -> bool {
        false
    }
    pub fn save(&mut self, _path: &Path) -> Result<(), String> {
        Err("精简版 Textm 仅支持纯文本文件编辑".into())
    }
}

pub fn column_name(mut col: usize) -> String {
    let mut out = String::new();
    loop {
        out.insert(0, (b'A' + (col % 26) as u8) as char);
        if col < 26 {
            break;
        }
        col = col / 26 - 1;
    }
    out
}

pub fn cell_name(row: usize, col: usize) -> String {
    format!("{}{}", column_name(col), row + 1)
}

pub fn parse_ref(reference: &str) -> Option<(usize, usize)> {
    let text = reference.trim().replace('$', "");
    let split = text.find(|c: char| c.is_ascii_digit())?;
    if split == 0 {
        return None;
    }
    let (letters, digits) = text.split_at(split);
    if !letters.chars().all(|c| c.is_ascii_alphabetic())
        || !digits.chars().all(|c| c.is_ascii_digit())
    {
        return None;
    }
    let mut col = 0usize;
    for ch in letters.to_ascii_uppercase().chars() {
        col = col * 26 + (ch as u8 - b'A' + 1) as usize;
    }
    let row = digits.parse::<usize>().ok()?;
    if row == 0 {
        return None;
    }
    Some((row - 1, col - 1))
}

pub fn translate_formula(formula: &str, _row_delta: i32, _col_delta: i32) -> String {
    formula.to_string()
}

pub fn cell_display(book: &Workbook, row: usize, col: usize) -> String {
    book.display(book.active, row, col)
}

pub fn is_numeric(book: &Workbook, row: usize, col: usize) -> bool {
    matches!(book.value(book.active, row, col), Value::Number(_))
}
