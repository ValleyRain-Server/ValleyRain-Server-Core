//! 精简版 Textm：Emmet 展开已移除。

pub fn expand_html(_abbr: &str) -> Option<String> {
    None
}

pub fn expand_css(_abbr: &str) -> Option<String> {
    None
}

pub fn indent_lines(text: &str, indent: &str) -> String {
    text.lines()
        .map(|line| format!("{indent}{line}"))
        .collect::<Vec<_>>()
        .join("\n")
}
