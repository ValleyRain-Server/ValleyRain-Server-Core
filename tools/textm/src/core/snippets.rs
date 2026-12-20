//! 代码片段：按语言提供常用骨架，插入时按当前缩进对齐。
//!
//! 用户可在 `%APPDATA%\Textm\snippets.ini` 中追加自定义片段（语言扩展点）。

use std::sync::{Mutex, OnceLock};

use super::language::Language;

#[derive(Clone, Copy)]
pub struct Snippet {
    pub name: &'static str,
    pub language: Language,
    pub body: &'static str,
}

static CUSTOM: OnceLock<Mutex<Vec<Snippet>>> = OnceLock::new();
static MARKET: OnceLock<Mutex<Vec<Snippet>>> = OnceLock::new();

fn custom_store() -> &'static Mutex<Vec<Snippet>> {
    CUSTOM.get_or_init(|| Mutex::new(Vec::new()))
}

fn market_store() -> &'static Mutex<Vec<Snippet>> {
    MARKET.get_or_init(|| Mutex::new(Vec::new()))
}

fn push_items(list: &mut Vec<Snippet>, items: Vec<(String, String, String)>) {
    for (name, language, body) in items {
        let Some(language) = Language::from_name(&language) else {
            continue;
        };
        if list
            .iter()
            .any(|snippet| snippet.name == name && snippet.language == language)
        {
            continue;
        }
        list.push(Snippet {
            name: Box::leak(name.into_boxed_str()),
            language,
            body: Box::leak(body.into_boxed_str()),
        });
    }
}

/// 注册用户片段：(名称, 语言名, 内容)；可多次调用（追加）。
pub fn register_custom(items: Vec<(String, String, String)>) {
    let mut list = match custom_store().lock() {
        Ok(guard) => guard,
        Err(e) => e.into_inner(),
    };
    push_items(&mut list, items);
}

/// 注册插件市场片段；关闭插件功能时可通过 [`clear_market`] 一次性移除。
pub fn register_market(items: Vec<(String, String, String)>) {
    let mut list = match market_store().lock() {
        Ok(guard) => guard,
        Err(e) => e.into_inner(),
    };
    push_items(&mut list, items);
}

pub fn clear_market() {
    let mut list = match market_store().lock() {
        Ok(guard) => guard,
        Err(e) => e.into_inner(),
    };
    list.clear();
}

// ---------------------------------------------------------------- LSP snippet

#[derive(Default)]
struct Emitter {
    text: String,
    line: usize,
    col: usize,
    first: Option<(usize, usize)>,
    final_pos: Option<(usize, usize)>,
}

impl Emitter {
    fn emit(&mut self, ch: char) {
        self.text.push(ch);
        if ch == '\n' {
            self.line += 1;
            self.col = 0;
        } else {
            self.col += 1;
        }
    }

    fn mark(&mut self, number: usize) {
        let position = (self.line, self.col);
        if number == 0 {
            self.final_pos = Some(position);
        } else if self.first.is_none() {
            self.first = Some(position);
        }
    }
}

/// 展开 LSP snippet：支持 `$1`、`${1:默认}`、`${1|a,b|}`、`$0` 与转义。
/// 返回展开后的文本，以及光标相对插入点的 (行, 列) 偏移。
pub fn expand_lsp(template: &str) -> (String, Option<(usize, usize)>) {
    let chars: Vec<char> = template.chars().collect();
    let mut emitter = Emitter::default();
    let mut index = 0;
    parse_lsp(&chars, &mut index, chars.len(), &mut emitter);
    let cursor = emitter.final_pos.or(emitter.first);
    (emitter.text, cursor)
}

fn parse_lsp(chars: &[char], index: &mut usize, end: usize, out: &mut Emitter) {
    while *index < end {
        let ch = chars[*index];
        if ch == '\\' && *index + 1 < end {
            let next = chars[*index + 1];
            if matches!(next, '$' | '}' | '\\' | '{') {
                out.emit(next);
                *index += 2;
                continue;
            }
            out.emit(ch);
            *index += 1;
            continue;
        }
        if ch != '$' {
            out.emit(ch);
            *index += 1;
            continue;
        }
        *index += 1;
        if *index >= end {
            out.emit('$');
            break;
        }
        let next = chars[*index];
        if next == '$' {
            out.emit('$');
            *index += 1;
            continue;
        }
        if next.is_ascii_digit() {
            let mut number = 0usize;
            while *index < end && chars[*index].is_ascii_digit() {
                number = number * 10 + chars[*index] as usize - '0' as usize;
                *index += 1;
            }
            out.mark(number);
            continue;
        }
        if next != '{' {
            out.emit('$');
            continue;
        }
        *index += 1;
        let mut number = 0usize;
        let mut digits = false;
        while *index < end && chars[*index].is_ascii_digit() {
            number = number * 10 + chars[*index] as usize - '0' as usize;
            *index += 1;
            digits = true;
        }
        if !digits {
            // ${TM_FILENAME} 等变量：暂不替换。
            let close = find_close(chars, *index, end);
            *index = (close + 1).min(end);
            continue;
        }
        if *index >= end {
            out.mark(number);
            break;
        }
        match chars[*index] {
            '}' => {
                out.mark(number);
                *index += 1;
            }
            ':' => {
                out.mark(number);
                *index += 1;
                let close = find_close(chars, *index, end);
                parse_lsp(chars, index, close, out);
                *index = close.min(end);
                if *index < end && chars[*index] == '}' {
                    *index += 1;
                }
            }
            '|' => {
                out.mark(number);
                *index += 1;
                let mut option_end = *index;
                while option_end < end {
                    let current = chars[option_end];
                    if current == '\\' {
                        option_end += 2;
                        continue;
                    }
                    if current == ',' || current == '|' {
                        break;
                    }
                    option_end += 1;
                }
                let stop = option_end.min(end);
                parse_lsp(chars, index, stop, out);
                while *index < end && chars[*index] != '|' {
                    if chars[*index] == '\\' {
                        *index += 2;
                    } else {
                        *index += 1;
                    }
                }
                if *index < end {
                    *index += 1;
                }
                if *index < end && chars[*index] == '}' {
                    *index += 1;
                }
            }
            _ => {
                out.mark(number);
                let close = find_close(chars, *index, end);
                *index = (close + 1).min(end);
            }
        }
    }
}

/// 找到与 `${` 配对的 `}`（支持嵌套）。
fn find_close(chars: &[char], mut index: usize, end: usize) -> usize {
    let mut depth = 0usize;
    while index < end {
        match chars[index] {
            '\\' => index += 2,
            '$' if index + 1 < end && chars[index + 1] == '{' => {
                depth += 1;
                index += 2;
            }
            '}' => {
                if depth == 0 {
                    return index;
                }
                depth -= 1;
                index += 1;
            }
            _ => index += 1,
        }
    }
    end
}

fn snapshot(store: &'static OnceLock<Mutex<Vec<Snippet>>>) -> Vec<Snippet> {
    let list = match store.get_or_init(|| Mutex::new(Vec::new())).lock() {
        Ok(guard) => guard,
        Err(e) => e.into_inner(),
    };
    list.clone()
}

const SNIPPETS: &[Snippet] = &[
    Snippet {
        name: "main 函数",
        language: Language::Rust,
        body: "fn main() {\n    println!(\"Hello, world!\");\n}",
    },
    Snippet {
        name: "结构体 + impl",
        language: Language::Rust,
        body: "struct Point {\n    x: f64,\n    y: f64,\n}\n\nimpl Point {\n    fn new(x: f64, y: f64) -> Self {\n        Self { x, y }\n    }\n}",
    },
    Snippet {
        name: "测试函数",
        language: Language::Rust,
        body: "#[cfg(test)]\nmod tests {\n    use super::*;\n\n    #[test]\n    fn it_works() {\n        assert_eq!(2 + 2, 4);\n    }\n}",
    },
    Snippet {
        name: "for 循环",
        language: Language::Rust,
        body: "for item in items {\n    println!(\"{item:?}\");\n}",
    },
    Snippet {
        name: "match 表达式",
        language: Language::Rust,
        body: "match value {\n    Some(v) => {}\n    None => {}\n}",
    },
    Snippet {
        name: "if __name__",
        language: Language::Python,
        body: "if __name__ == \"__main__\":\n    main()",
    },
    Snippet {
        name: "类定义",
        language: Language::Python,
        body: "class MyClass:\n    def __init__(self):\n        pass\n\n    def method(self):\n        pass",
    },
    Snippet {
        name: "函数定义",
        language: Language::Python,
        body: "def function_name(arg):\n    \"\"\"说明。\"\"\"\n    return arg",
    },
    Snippet {
        name: "类定义",
        language: Language::JavaScript,
        body: "class MyClass {\n  constructor() {}\n\n  method() {}\n}",
    },
    Snippet {
        name: "箭头函数",
        language: Language::JavaScript,
        body: "const handler = (event) => {\n  console.log(event);\n};",
    },
    Snippet {
        name: "异步函数",
        language: Language::TypeScript,
        body: "async function load(): Promise<void> {\n  const response = await fetch(url);\n  const data = await response.json();\n}",
    },
    Snippet {
        name: "main 函数",
        language: Language::C,
        body: "int main(int argc, char **argv) {\n    return 0;\n}",
    },
    Snippet {
        name: "头文件保护",
        language: Language::C,
        body: "#ifndef HEADER_H\n#define HEADER_H\n\n\n\n#endif",
    },
    Snippet {
        name: "类定义",
        language: Language::Cpp,
        body: "class MyClass {\npublic:\n    MyClass() = default;\n    ~MyClass() = default;\n};",
    },
    Snippet {
        name: "main 函数",
        language: Language::Go,
        body: "func main() {\n\tfmt.Println(\"hello\")\n}",
    },
    Snippet {
        name: "结构体",
        language: Language::Go,
        body: "type Item struct {\n\tName string\n\tValue int\n}",
    },
    Snippet {
        name: "类定义",
        language: Language::Java,
        body: "public class Main {\n    public static void main(String[] args) {\n        System.out.println(\"hello\");\n    }\n}",
    },
    Snippet {
        name: "HTML5 骨架",
        language: Language::Html,
        body: "<!DOCTYPE html>\n<html lang=\"zh-CN\">\n<head>\n  <meta charset=\"utf-8\">\n  <title>标题</title>\n</head>\n<body>\n\n</body>\n</html>",
    },
    Snippet {
        name: "表格",
        language: Language::Markdown,
        body: "| 列1 | 列2 |\n| --- | --- |\n| 值1 | 值2 |",
    },
];

/// 某语言可用的片段（纯文本语言返回通用片段）。
pub fn list(language: Language) -> Vec<Snippet> {
    let mut out: Vec<Snippet> = SNIPPETS
        .iter()
        .copied()
        .filter(|s| s.language == language)
        .collect();
    out.extend(
        snapshot(&CUSTOM)
            .into_iter()
            .filter(|s| s.language == language),
    );
    out.extend(
        snapshot(&MARKET)
            .into_iter()
            .filter(|s| s.language == language),
    );
    out
}

/// 通用片段（任何语言都可插入）。
pub fn general() -> Vec<Snippet> {
    let mut out: Vec<Snippet> = SNIPPETS
        .iter()
        .copied()
        .filter(|s| matches!(s.language, Language::Plain | Language::Markdown))
        .collect();
    out.extend(
        snapshot(&CUSTOM)
            .into_iter()
            .filter(|s| matches!(s.language, Language::Plain | Language::Markdown)),
    );
    out.extend(
        snapshot(&MARKET)
            .into_iter()
            .filter(|s| matches!(s.language, Language::Plain | Language::Markdown)),
    );
    out
}

/// 插入文本时把除首行外的每一行加上当前缩进。
pub fn indented(body: &str, indent: &str) -> String {
    body.split('\n')
        .enumerate()
        .map(|(index, line)| {
            if index == 0 || line.is_empty() {
                line.to_string()
            } else {
                format!("{indent}{line}")
            }
        })
        .collect::<Vec<_>>()
        .join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rust_snippets_available() {
        let list = list(Language::Rust);
        assert!(!list.is_empty());
        assert!(list.iter().any(|s| s.name.contains("main")));
    }

    #[test]
    fn indentation_applies_to_following_lines() {
        let text = indented("a\nb\n\nc", "    ");
        assert_eq!(text, "a\n    b\n\n    c");
    }

    #[test]
    fn expands_lsp_snippets() {
        let (text, cursor) = expand_lsp("fn ${1:name}($2) {\n    $0\n}");
        assert_eq!(text, "fn name() {\n    \n}");
        assert_eq!(cursor, Some((1, 4)));

        let (text, cursor) = expand_lsp("${1|alpha,beta|} = $0");
        assert_eq!(text, "alpha = ");
        assert_eq!(cursor, Some((0, 8)));

        let (text, cursor) = expand_lsp("cost \\$5 ${1:value}");
        assert_eq!(text, "cost $5 value");
        assert_eq!(cursor, Some((0, 8)));
    }
}
