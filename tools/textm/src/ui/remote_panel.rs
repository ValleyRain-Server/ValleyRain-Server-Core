//! 远程面板：SSH 远端文件树与远端终端。

use crate::platform::console::{Key, KeyCode};
use crate::ui::app::{App, Focus, SidebarMode};

impl App {
    /// 打开远端文件树（首次进入时加载根目录）。
    pub fn remote_tree_focus(&mut self) {
        self.sidebar.mode = SidebarMode::Remote;
        self.config.sidebar = true;
        self.focus = Focus::Sidebar;
        self.resize(self.layout.cols, self.layout.rows);
        let Some(host) = self.remote.active_host().cloned() else {
            self.set_error("尚未配置远程主机：在 config.ini 添加 remote.<名称> = user@host");
            return;
        };
        if self.remote.tree.host.as_deref() != Some(host.name.as_str()) {
            match self.remote.tree_open(&host) {
                Ok(()) => self.set_status(format!(
                    "远端 {}：{}",
                    host.name,
                    if host.root.is_empty() { "~" } else { &host.root }
                )),
                Err(error) => self.set_error(error),
            }
        }
    }

    pub fn remote_tree_reload(&mut self) {
        let Some(host) = self.remote.active_host().cloned() else {
            self.set_error("尚未配置远程主机");
            return;
        };
        match self.remote.tree_refresh(&host) {
            Ok(()) => self.set_status(format!("已刷新远端 {}", host.name)),
            Err(error) => self.set_error(error),
        }
    }

    /// Enter：目录展开 / 折叠，文件下载到本地缓存后打开。
    pub fn remote_tree_activate(&mut self) {
        let index = self.remote.tree.selected;
        let Some(node) = self.remote.tree.node(index).cloned() else {
            return;
        };
        if node.is_dir {
            let Some(host) = self.remote.active_host().cloned() else {
                return;
            };
            if let Err(error) = self.remote.tree_toggle(&host, index) {
                self.set_error(error);
            }
            return;
        }
        self.open_remote_file(&node.path);
        self.focus = Focus::Editor;
    }

    /// 远端树按键。
    pub fn remote_tree_key(&mut self, key: Key) -> bool {
        use KeyCode::*;
        let len = self.remote.tree.entries.len();
        match key.code {
            Up => {
                if self.remote.tree.selected > 0 {
                    self.remote.tree.selected -= 1;
                }
                true
            }
            Down => {
                if self.remote.tree.selected + 1 < len {
                    self.remote.tree.selected += 1;
                }
                true
            }
            PageUp => {
                self.remote.tree.selected = self.remote.tree.selected.saturating_sub(10);
                true
            }
            PageDown => {
                self.remote.tree.selected = (self.remote.tree.selected + 10).min(len.saturating_sub(1));
                true
            }
            Home => {
                self.remote.tree.selected = 0;
                true
            }
            End => {
                self.remote.tree.selected = len.saturating_sub(1);
                true
            }
            Enter => {
                self.remote_tree_activate();
                true
            }
            Left => {
                let index = self.remote.tree.selected;
                if let Some(node) = self.remote.tree.node(index).cloned() {
                    if node.is_dir && node.expanded {
                        let Some(host) = self.remote.active_host().cloned() else {
                            return true;
                        };
                        if let Err(error) = self.remote.tree_toggle(&host, index) {
                            self.set_error(error);
                        }
                    } else if self.remote.tree.selected > 0 {
                        self.remote.tree.selected -= 1;
                    }
                }
                true
            }
            Right => {
                let index = self.remote.tree.selected;
                if let Some(node) = self.remote.tree.node(index).cloned() {
                    if node.is_dir && !node.expanded {
                        let Some(host) = self.remote.active_host().cloned() else {
                            return true;
                        };
                        if let Err(error) = self.remote.tree_toggle(&host, index) {
                            self.set_error(error);
                        }
                    }
                }
                true
            }
            Char('r') if !key.mods.ctrl && !key.mods.alt && !key.mods.shift => {
                self.remote_tree_reload();
                true
            }
            Char('t') if !key.mods.ctrl && !key.mods.alt && !key.mods.shift => {
                self.remote_terminal();
                true
            }
            Esc => {
                self.focus = Focus::Editor;
                true
            }
            _ => false,
        }
    }

    /// 在底部终端面板中打开远端交互 shell。
    pub fn remote_terminal(&mut self) {
        let Some(host) = self.remote.active_host().cloned() else {
            self.set_error("尚未配置远程主机：在 config.ini 添加 remote.<名称> = user@host");
            return;
        };
        let height = self.config.terminal_height.max(6);
        let cols = self.layout.cols.saturating_sub(4).max(20);
        match crate::platform::term::Terminal::spawn(
            &host.terminal_command(),
            cols,
            height.saturating_sub(2).max(3),
            &self.cwd,
        ) {
            Ok(term) => {
                self.terminal = Some(term);
                self.term_focus = true;
                self.resize(self.layout.cols, self.layout.rows);
                self.set_status(format!(
                    "远端终端：{}（Esc 返回编辑器）",
                    host.name
                ));
            }
            Err(error) => self.set_error(error),
        }
    }
}
