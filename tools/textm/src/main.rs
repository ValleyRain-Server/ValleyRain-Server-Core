//! Textm 2.1 —— Windows Server Core 终端 / 图形双模式编辑器。
//!
//! 零第三方依赖：控制台、DirectWrite、GDI+、剪贴板等全部通过手写 Win32 FFI 调用。

// 各模块按完整 API 设计，部分入口在后续阶段（GUI / docx / xlsx）接入。
#![allow(dead_code)]

mod config;
mod core;
mod debug;
mod docx;
mod emmet;
mod extension;
mod gui;
mod image;
mod lsp;
mod market;
mod platform;
mod plugin;
mod remote;
mod render;
mod task;
mod ui;
mod xlsx;

use std::path::PathBuf;

use crate::ui::app::App;

fn main() {
    // Boa 解析 / 执行插件脚本时递归较深，给主线程更大的栈（避免调试版栈溢出）。
    let handle = std::thread::Builder::new()
        .name("textm-main".into())
        .stack_size(32 * 1024 * 1024)
        .spawn(real_main)
        .expect("无法创建主线程");
    let code = handle.join().unwrap_or(1);
    std::process::exit(code);
}

fn real_main() -> i32 {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut width = 100usize;
    let mut height = 30usize;
    let mut dump: Option<String> = None;
    let mut theme: Option<String> = None;
    let mut sidebar = true;
    let mut minimap = true;
    let mut gui = false;
    let mut self_test = false;
    let mut files: Vec<PathBuf> = Vec::new();

    let mut index = 0usize;
    while index < args.len() {
        let arg = args[index].as_str();
        match arg {
            "-h" | "--help" => {
                print_help();
                return 0;
            }
            "-v" | "--version" => {
                println!("Textm 2.1.0");
                return 0;
            }
            "--self-test" => self_test = true,
            "--gui" => gui = true,
            "--tui" => gui = false,
            "--no-sidebar" => sidebar = false,
            "--no-minimap" => minimap = false,
            "--theme" => {
                index += 1;
                theme = args.get(index).cloned();
            }
            "--dump" => {
                index += 1;
                match args.get(index) {
                    Some(path) => dump = Some(path.clone()),
                    None => {
                        eprintln!("--dump 需要一个输出文件路径");
                        return 2;
                    }
                }
            }
            "--width" => {
                index += 1;
                width = args.get(index).and_then(|v| v.parse().ok()).unwrap_or(100);
            }
            "--height" => {
                index += 1;
                height = args.get(index).and_then(|v| v.parse().ok()).unwrap_or(30);
            }
            other if other.starts_with('-') => {
                eprintln!("未知参数：{other}（使用 --help 查看用法）");
                return 2;
            }
            other => files.push(PathBuf::from(other)),
        }
        index += 1;
    }

    let mut config = config::Config::load();
    // 语言扩展点：加载配置目录下的 languages/*.ini。
    let language_dir = config::Config::path()
        .parent()
        .map(|path| path.to_path_buf())
        .unwrap_or_default();
    let customs = crate::core::language_ext::load(&language_dir);
    crate::core::language::register_custom_languages(customs);
    let snippets = crate::core::language_ext::load_snippets(&language_dir);
    crate::core::snippets::register_custom(snippets);
    if let Some(theme) = theme {
        config.theme = theme;
    }
    if !sidebar {
        config.sidebar = false;
    }
    if !minimap {
        config.minimap = false;
    }

    if self_test {
        return self_test::run(&config);
    }
    if let Some(path) = dump {
        return dump_ui(config, files, width, height, &path);
    }
    if gui || config.gui {
        return match gui::run(config, files) {
            Ok(code) => code,
            Err(e) => {
                eprintln!("GUI 启动失败：{e}");
                platform::log::error(&format!("GUI 启动失败：{e}"));
                3
            }
        };
    }
    match ui::tui::run(config, files) {
        Ok(code) => code,
        Err(e) => {
            eprintln!("启动失败：{e}");
            platform::log::error(&format!("TUI 启动失败：{e}"));
            1
        }
    }
}

fn dump_ui(config: config::Config, files: Vec<PathBuf>, width: usize, height: usize, path: &str) -> i32 {
    let mut app = App::new(config, files, false);
    app.resize(width.max(20), height.max(8));
    let canvas = app.render();
    let mut text = String::new();
    for y in 0..canvas.grid.rows {
        for x in 0..canvas.grid.cols {
            let Some(cell) = canvas.grid.get(x, y) else {
                continue;
            };
            if cell.cont {
                continue;
            }
            text.push(cell.ch);
        }
        while text.ends_with(' ') {
            text.pop();
        }
        text.push('\n');
    }
    if path == "-" {
        print!("{text}");
        return 0;
    }
    match std::fs::write(path, text) {
        Ok(()) => {
            println!("界面已渲染到 {path}（{width}×{height}）");
            0
        }
        Err(e) => {
            eprintln!("写入失败：{e}");
            1
        }
    }
}

fn print_help() {
    println!(
        r#"Textm 精简版 2.1 —— Windows Server Core 纯文本编辑器（TUI / GUI，零依赖）

用法：
  textm.exe [选项] [文件…]

选项：
  -h, --help             显示本帮助
  -v, --version          显示版本号
      --theme <名称>     启动主题（vscode-dark、dracula、nord…）
      --no-sidebar       启动时隐藏资源管理器
      --no-minimap       启动时关闭小地图
      --gui              图形窗口模式
      --self-test        运行自检并退出
      --dump <文件>      把界面渲染为文本后退出（- 表示标准输出）
      --width <列数>     --dump 的宽度（默认 100）
      --height <行数>    --dump 的高度（默认 30）

常用快捷键：
  Ctrl+N/O/S/W/Q   新建 / 文件浏览器 / 保存 / 关闭标签 / 退出
  Alt+M            打开文件（文件选择器）
  Shift+W / Esc    进入编辑模式 / 退出（仅在设置开启审阅模式时需要）
  Ctrl+Z/Y         撤销 / 重做
  Ctrl+F/H         查找 / 替换（Alt+C 大小写、Alt+W 全词、Alt+R 正则）
  F3               命令面板        Ctrl+P 快速打开文件
  Ctrl+Shift+P     命令面板（同 F3）
  Ctrl+B           资源管理器      Ctrl+Shift+E 聚焦资源管理器
  Ctrl+D           选中下一个相同词  Ctrl+Shift+L 选中所有出现
  Ctrl+Shift+\     跳转到匹配括号    Ctrl+J 合并行
  Ctrl+Enter       下方插入行        Ctrl+Shift+Enter 上方插入行
  Ctrl+,           设置…
  Ctrl+Shift+K     删除当前行
  F1               完整帮助        Shift+F1 键位速查   F4 菜单
  Alt+↑/↓          上移 / 下移行   Ctrl+/ 切换行注释
  Ctrl+Alt+↑/↓     添加多光标
  Alt+Z / Alt+Shift+M 自动换行 / 小地图
  Ctrl+Shift+[     折叠当前块

配置文件：%APPDATA%\Textm\config.ini（可用 TEXTM_CONFIG 覆盖）
关于：帮助菜单 → 关于 Textm
"#
    );
}

mod self_test {
    use super::*;
    use crate::config::Config;
    use crate::core::document::Document;
    use crate::core::encoding::{self, Encoding, Eol};
    use crate::core::highlight::{self, LexState};
    use crate::core::language::Language;
    use crate::core::search::{SearchEngine, SearchOptions};

    pub fn run(config: &Config) -> i32 {
        let mut passed = 0;
        let mut failed = 0;
        let mut check = |name: &str, result: Result<(), String>| {
            match result {
                Ok(()) => {
                    println!("[ OK ] {name}");
                    passed += 1;
                }
                Err(e) => {
                    println!("[FAIL] {name}: {e}");
                    failed += 1;
                }
            }
        };

        check("缓冲区与编辑", (|| -> Result<(), String> {
            let mut doc = Document::from_text("abc", None);
            doc.set_cursor(crate::core::document::Pos::new(0, 1));
            doc.insert_text("X");
            if doc.text() == "aXbc" { Ok(()) } else { Err(format!("得到 {}", doc.text())) }
        })());

        check("撤销与重做", (|| -> Result<(), String> {
            let mut doc = Document::from_text("abc", None);
            doc.set_cursor(crate::core::document::Pos::new(0, 3));
            doc.insert_text("d");
            doc.undo();
            if doc.text() != "abc" { return Err("撤销失败".into()); }
            doc.redo();
            if doc.text() != "abcd" { return Err("重做失败".into()); }
            Ok(())
        })());

        check("GBK 往返", (|| -> Result<(), String> {
            let bytes = encoding::encode("中文\r\n第二行", Encoding::Gbk, Eol::CrLf);
            let decoded = encoding::decode(&bytes);
            if decoded.encoding == Encoding::Gbk && decoded.text == "中文\n第二行" { Ok(()) } else { Err("GBK 解码不一致".into()) }
        })());

        check("UTF-16LE 往返", (|| -> Result<(), String> {
            let bytes = encoding::encode("Textm 中文", Encoding::Utf16Le, Eol::Lf);
            let decoded = encoding::decode(&bytes);
            if decoded.text == "Textm 中文" { Ok(()) } else { Err(decoded.text) }
        })());

        check("查找与替换", (|| -> Result<(), String> {
            let doc = Document::from_text("hello world\nhello", None);
            let engine = SearchEngine::new("hello", SearchOptions::default());
            let all = engine.find_all(&doc);
            if all.len() == 2 { Ok(()) } else { Err(format!("找到 {} 处", all.len())) }
        })());

        check("语法高亮", (|| -> Result<(), String> {
            let mut state = LexState::Normal;
            let tokens = highlight::highlight(Language::Rust, "fn main() {}", &mut state);
            if tokens.iter().any(|t| t.kind == highlight::TokenKind::Keyword) { Ok(()) } else { Err("没有识别到关键字".into()) }
        })());

        check("保存与读取", (|| -> Result<(), String> {
            let path = std::env::temp_dir().join("textm-basic-selftest.txt");
            let mut doc = Document::from_text("第一行\nsecond line", None);
            doc.path = Some(path.clone());
            doc.save().map_err(|e| e)?;
            let loaded = Document::load(&path).map_err(|e| e)?;
            let _ = std::fs::remove_file(&path);
            if loaded.text() == "第一行\nsecond line" { Ok(()) } else { Err("内容不一致".into()) }
        })());

        check("界面渲染", (|| -> Result<(), String> {
            let mut app = App::new(config.clone(), Vec::new(), false);
            app.resize(100, 30);
            let canvas = app.render();
            let mut text = String::new();
            for x in 0..canvas.grid.cols {
                if let Some(cell) = canvas.grid.get(x, 0) {
                    if !cell.cont { text.push(cell.ch); }
                }
            }
            if text.contains("Textm") { Ok(()) } else { Err(format!("首行：{text:?}")) }
        })());

        check("精简版菜单与关于页", (|| -> Result<(), String> {
            let app = App::new(config.clone(), Vec::new(), false);
            let menus = app.menus();
            if menus.iter().any(|m| m.title == "插件" || m.title == "调试") {
                return Err("精简版仍显示已移除的高级菜单".into());
            }
            if !menus.iter().any(|m| m.title == "帮助" && m.items.iter().any(|i| i.title == "关于 Textm")) {
                return Err("帮助菜单缺少「关于 Textm」".into());
            }
            Ok(())
        })());

        check("设置页", (|| -> Result<(), String> {
            let mut app = App::new(config.clone(), Vec::new(), false);
            app.resize(100, 30);
            app.open_settings();
            if app.settings_rows().is_empty() { return Err("设置页没有条目".into()); }
            if let Some(page) = app.settings.as_mut() { page.category = 1; page.selected = 0; }
            let before = app.config.theme.clone();
            app.settings_adjust(1);
            if app.config.theme == before { return Err("主题未切换".into()); }
            Ok(())
        })());

        println!("\n自检结果：{passed} 通过，{failed} 失败");
        if failed == 0 { 0 } else { 1 }
    }
}
