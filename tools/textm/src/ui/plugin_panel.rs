//! 插件面板：已安装插件、GitHub / ZIP 市场、安装与卸载、插件设置与菜单。

use std::path::PathBuf;

use crate::market;
use crate::platform::console::{Key, KeyCode};
use crate::ui::app::{
    App, ConfirmAction, ConfirmState, Focus, ListItem, ListKind, ListState, Overlay, SidebarMode,
};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum PluginRowKind {
    Installed(usize),
    Market(usize),
}

#[derive(Clone)]
pub struct PluginRow {
    pub kind: PluginRowKind,
    pub title: String,
    pub detail: String,
}

impl App {
    /// 侧栏插件视图的可见行：先已安装，后市场。
    pub fn plugin_rows(&self) -> Vec<PluginRow> {
        let mut rows = Vec::new();
        for (index, ext) in self.extensions.iter().enumerate() {
            rows.push(PluginRow {
                kind: PluginRowKind::Installed(index),
                title: format!(
                    "{} {}  {}",
                    if ext.enabled { "●" } else { "○" },
                    ext.name,
                    ext.version
                ),
                detail: if ext.description.is_empty() {
                    ext.source.clone()
                } else {
                    format!("{} · {}", ext.source, ext.description)
                },
            });
        }
        for (index, plugin) in self.market.iter().enumerate() {
            let installed = self.extensions.iter().find(|ext| ext.name == plugin.name);
            let (mark, suffix) = match installed {
                Some(ext) if market::version_newer(&plugin.version, &ext.version) => {
                    ("↑", format!("  {} → {}", ext.version, plugin.version))
                }
                Some(_) => ("＝", String::new()),
                None => ("＋", String::new()),
            };
            rows.push(PluginRow {
                kind: PluginRowKind::Market(index),
                title: format!("{mark} {}  {}{}", plugin.name, plugin.version, suffix),
                detail: if plugin.description.is_empty() {
                    format!("市场 · {}", plugin.download)
                } else {
                    format!("市场 · {}", plugin.description)
                },
            });
        }
        rows
    }

    pub fn plugin_panel_focus(&mut self) {
        self.sidebar.mode = SidebarMode::Plugins;
        self.config.sidebar = true;
        self.focus = Focus::Sidebar;
        self.resize(self.layout.cols, self.layout.rows);
        if !self.config.plugins_enabled {
            self.market_note = "插件功能未开启：Ctrl+, 设置 → 插件功能".into();
            return;
        }
        if !self.market_loaded && self.plugin_job.is_none() {
            if self.config.plugin_market.trim().is_empty() {
                self.market_note =
                    "未配置市场索引：命令面板「插件：设置市场索引…」，或直接粘贴 GitHub 地址安装"
                        .into();
            } else {
                self.start_market_fetch();
            }
        }
        self.clamp_plugin_selection();
    }

    fn clamp_plugin_selection(&mut self) {
        let len = self.plugin_rows().len();
        self.plugin_selected = self.plugin_selected.min(len.saturating_sub(1));
    }

    pub fn plugin_panel_key(&mut self, key: Key) -> bool {
        use KeyCode::*;
        let len = self.plugin_rows().len();
        match key.code {
            Up => {
                if self.plugin_selected > 0 {
                    self.plugin_selected -= 1;
                }
                true
            }
            Down => {
                if self.plugin_selected + 1 < len {
                    self.plugin_selected += 1;
                }
                true
            }
            Home => {
                self.plugin_selected = 0;
                true
            }
            End => {
                self.plugin_selected = len.saturating_sub(1);
                true
            }
            Enter => {
                self.plugin_activate_selected();
                true
            }
            Char(' ') | Char('e') if !key.mods.ctrl && !key.mods.alt => {
                if let Some(row) = self.plugin_rows().get(self.plugin_selected).cloned() {
                    if let PluginRowKind::Installed(index) = row.kind {
                        if let Some(ext) = self.extensions.get(index) {
                            let name = ext.name.clone();
                            self.plugin_toggle(&name);
                        }
                    }
                }
                true
            }
            Char('i') if !key.mods.ctrl && !key.mods.alt => {
                self.plugin_install_selected();
                true
            }
            Char('x') | Delete if !key.mods.ctrl && !key.mods.alt => {
                self.plugin_uninstall_selected();
                true
            }
            Char('g') if !key.mods.ctrl && !key.mods.alt => {
                self.plugin_install_url_prompt();
                true
            }
            Char('o') if !key.mods.ctrl && !key.mods.alt => {
                self.open_extension_dir();
                true
            }
            Char('s') if !key.mods.ctrl && !key.mods.alt => {
                self.open_plugin_settings();
                true
            }
            Char('m') if !key.mods.ctrl && !key.mods.alt => {
                self.open_plugin_menu();
                true
            }
            Char('r') if !key.mods.ctrl && !key.mods.alt => {
                self.reload_extensions();
                self.reload_plugins();
                let (names, _) = crate::extension::register_contributions(&self.extensions);
                self.plugin_theme_names = names;
                self.market_loaded = false;
                self.start_market_fetch();
                self.set_status("已重新扫描插件");
                true
            }
            Esc => {
                self.focus = Focus::Editor;
                true
            }
            _ => false,
        }
    }

    pub fn plugin_activate_selected(&mut self) {
        let Some(row) = self.plugin_rows().get(self.plugin_selected).cloned() else {
            return;
        };
        match row.kind {
            PluginRowKind::Installed(index) => {
                if let Some(ext) = self.extensions.get(index) {
                    let name = ext.name.clone();
                    self.plugin_toggle(&name);
                }
            }
            PluginRowKind::Market(_) => self.plugin_install_selected(),
        }
    }

    fn plugin_toggle(&mut self, name: &str) {
        if !self.config.plugins_enabled {
            self.set_error("插件功能未开启：Ctrl+, 设置 → 插件功能");
            return;
        }
        let was_enabled = self
            .extensions
            .iter()
            .find(|ext| ext.name == name)
            .map(|ext| ext.enabled)
            .unwrap_or(true);
        self.config.disabled_plugins.retain(|item| item != name);
        if was_enabled {
            self.config.disabled_plugins.push(name.to_string());
        }
        self.reload_extensions();
        self.reload_plugins();
        let (names, _) = crate::extension::register_contributions(&self.extensions);
        self.plugin_theme_names = names;
        self.set_status(format!(
            "插件 {name}：{}",
            if was_enabled { "已禁用" } else { "已启用" }
        ));
    }

    pub fn plugin_install_selected(&mut self) {
        if !self.config.plugins_enabled {
            self.set_error("插件功能未开启：Ctrl+, 设置 → 插件功能");
            return;
        }
        let Some(row) = self.plugin_rows().get(self.plugin_selected).cloned() else {
            return;
        };
        let plugin = match row.kind {
            PluginRowKind::Market(index) => self.market.get(index).cloned(),
            PluginRowKind::Installed(index) => {
                let name = self
                    .extensions
                    .get(index)
                    .map(|ext| ext.name.as_str())
                    .unwrap_or("");
                self.market
                    .iter()
                    .find(|plugin| plugin.name == name)
                    .cloned()
            }
        };
        let Some(plugin) = plugin else {
            self.set_error("所选插件不在市场中，可用 g 粘贴 GitHub / ZIP 地址安装");
            return;
        };
        if self.plugin_job.is_some() {
            self.set_error("已有插件任务在进行中，请稍候");
            return;
        }
        self.overlay = Overlay::Confirm(ConfirmState {
            title: "安装插件".into(),
            message: format!("安装「{} {}」？同名插件会被覆盖。", plugin.display(), plugin.version),
            selected: 1,
            action: ConfirmAction::PluginInstall(plugin.download.clone()),
        });
    }

    pub fn plugin_install_url_prompt(&mut self) {
        self.open_prompt(
            crate::ui::app::PromptKind::PluginInstallUrl,
            "GitHub 仓库 / owner/repo / ZIP 地址",
            "",
        );
    }

    pub fn plugin_uninstall_selected(&mut self) {
        if !self.config.plugins_enabled {
            self.set_error("插件功能未开启：Ctrl+, 设置 → 插件功能");
            return;
        }
        let Some(row) = self.plugin_rows().get(self.plugin_selected).cloned() else {
            return;
        };
        let PluginRowKind::Installed(index) = row.kind else {
            self.set_error("只能卸载已安装的插件");
            return;
        };
        let Some(ext) = self.extensions.get(index) else {
            return;
        };
        let name = ext.name.clone();
        let dir = ext.dir.clone();
        self.overlay = Overlay::Confirm(ConfirmState {
            title: "卸载插件".into(),
            message: format!(
                "确定删除插件「{name}」？此操作不可撤销。"
            ),
            selected: 1,
            action: ConfirmAction::PluginUninstall(dir, name),
        });
    }

    pub fn uninstall_plugin(&mut self, dir: &PathBuf, name: &str) {
        if let Err(error) = std::fs::remove_dir_all(dir) {
            self.set_error(format!("卸载失败：{error}"));
            return;
        }
        self.config.disabled_plugins.retain(|item| item != name);
        self.reload_extensions();
        self.reload_plugins();
        let (names, _) = crate::extension::register_contributions(&self.extensions);
        self.plugin_theme_names = names;
        self.clamp_plugin_selection();
        self.set_status(format!("已卸载插件 {name}"));
    }

    pub fn start_market_fetch(&mut self) {
        if self.plugin_job.is_some() {
            return;
        }
        let url = self.config.plugin_market.trim().to_string();
        if url.is_empty() {
            self.market_note =
                "未配置市场索引：命令面板「插件：设置市场索引…」".into();
            return;
        }
        self.plugin_job = Some(market::spawn_market(url));
        self.set_status("正在获取插件市场…");
    }

    pub fn start_plugin_install(&mut self, url: &str) {
        if !self.config.plugins_enabled {
            self.set_error("插件功能未开启：Ctrl+, 设置 → 插件功能");
            return;
        }
        if self.plugin_job.is_some() {
            self.set_error("已有插件任务在进行中，请稍候");
            return;
        }
        let dir = crate::config::Config::path()
            .parent()
            .map(|dir| dir.join("plugins"))
            .unwrap_or_else(|| PathBuf::from("plugins"));
        self.plugin_job = Some(market::spawn_install(url.to_string(), dir));
        self.set_status("正在安装插件…");
    }

    /// 主循环轮询后台安装 / 市场任务。
    pub fn poll_plugin_job(&mut self) {
        use std::sync::mpsc::TryRecvError;
        let outcome = match self.plugin_job.as_ref() {
            None => None,
            Some(job) => match job.rx.try_recv() {
                Ok(result) => Some((job.kind, result)),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => {
                    Some((job.kind, Err("插件任务意外中断".to_string())))
                }
            },
        };
        let Some((kind, result)) = outcome else {
            return;
        };
        self.plugin_job = None;
        match (kind, result) {
            (market::JobKind::Market, Ok(market::JobResult::Market(list))) => {
                let count = list.len();
                self.market = list;
                self.market_loaded = true;
                market::save_cache(&self.market);
                self.market_note = if count == 0 {
                    "市场索引为空".into()
                } else {
                    format!("市场：{count} 个插件")
                };
                self.clamp_plugin_selection();
                self.set_status(format!("插件市场已更新：{count} 个插件"));
            }
            (market::JobKind::Install, Ok(market::JobResult::Installed(name))) => {
                self.reload_extensions();
                self.reload_plugins();
                let (names, _) = crate::extension::register_contributions(&self.extensions);
                self.plugin_theme_names = names;
                self.clamp_plugin_selection();
                self.set_status(format!("已安装插件 {name}"));
            }
            (_, Err(error)) => {
                self.market_note = error.clone();
                self.set_error(error);
            }
            _ => {}
        }
    }

    // ------------------------------------------------------------ 命令贡献

    /// 已启用插件的状态栏项（清单 + 运行时）。
    pub fn plugin_status_contributions(&self) -> Vec<crate::extension::StatusContribution> {
        if !self.config.plugins_enabled {
            return Vec::new();
        }
        let mut out: Vec<crate::extension::StatusContribution> = Vec::new();
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            for item in &ext.status_bar {
                if let Some(existing) = out.iter_mut().find(|existing| existing.id == item.id) {
                    *existing = item.clone();
                } else {
                    out.push(item.clone());
                }
            }
        }
        for item in &self.plugin_status_items {
            if let Some(existing) = out.iter_mut().find(|existing| existing.id == item.id) {
                *existing = item.clone();
            } else {
                out.push(item.clone());
            }
        }
        out
    }

    /// 稳定的插件命令 id 列表（供状态栏点击索引）。
    pub fn plugin_action_ids(&self) -> Vec<String> {
        let mut ids: Vec<String> = Vec::new();
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            for command in &ext.commands {
                if !ids.contains(&command.id) {
                    ids.push(command.id.clone());
                }
            }
        }
        for (id, _, _) in &self.plugin.commands {
            if !ids.contains(id) {
                ids.push(id.clone());
            }
        }
        ids
    }

    /// 组合键对应的插件命令（清单 + 运行时）。
    pub fn plugin_binding_for(&self, combo: &str) -> Option<String> {
        if !self.config.plugins_enabled {
            return None;
        }
        let combo = combo.trim().to_ascii_lowercase();
        if let Some((_, command)) = self
            .plugin_keybindings
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(&combo))
        {
            return Some(command.clone());
        }
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            if let Some(binding) = ext
                .keybindings
                .iter()
                .find(|binding| binding.key.eq_ignore_ascii_case(&combo))
            {
                return Some(binding.command.clone());
            }
        }
        None
    }

    pub fn plugin_action_title(&self, id: &str) -> String {
        for ext in &self.extensions {
            if let Some(command) = ext.commands.iter().find(|command| command.id == id) {
                return format!("{}：{}", ext.name, command.title);
            }
        }
        if let Some((_, title, extension)) = self.plugin.commands.iter().find(|(cid, _, _)| cid == id) {
            return format!("{extension}：{title}");
        }
        id.to_string()
    }

    /// 执行插件命令 id（声明式命令进任务面板，JS 命令进插件宿主）。
    pub fn run_plugin_action(&mut self, id: &str) {
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            if let Some(command) = ext.commands.iter().find(|command| command.id == id) {
                if command.program.is_some() {
                    let task = ext.task(command, &self.sidebar.root);
                    self.start_task(task);
                } else {
                    self.run_plugin_command(id);
                }
                return;
            }
        }
        if self.plugin.commands.iter().any(|(cid, _, _)| cid == id) {
            self.run_plugin_command(id);
            return;
        }
        self.set_error(format!("插件命令不存在或未启用：{id}"));
    }

    pub fn open_plugin_menu(&mut self) {
        let mut items = Vec::new();
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            for id in &ext.menu_commands {
                let title = ext
                    .commands
                    .iter()
                    .find(|command| &command.id == id)
                    .map(|command| command.title.clone())
                    .unwrap_or_else(|| id.clone());
                items.push(ListItem {
                    title: format!("{}：{}", ext.name, title),
                    detail: id.clone(),
                    command: None,
                    path: None,
                    line: None,
                    value: Some(id.clone()),
                });
            }
        }
        for (title, command) in &self.plugin_menu_items {
            items.push(ListItem {
                title: if title.is_empty() {
                    command.clone()
                } else {
                    title.clone()
                },
                detail: command.clone(),
                command: None,
                path: None,
                line: None,
                value: Some(command.clone()),
            });
        }
        if items.is_empty() {
            self.set_error("没有插件菜单项：在 textm.json 的 menus 中声明 command");
            return;
        }
        self.open_list(ListState::new(ListKind::PluginMenu, "插件菜单", items));
    }

    pub fn open_plugin_settings(&mut self) {
        let mut items = Vec::new();
        for ext in &self.extensions {
            if !ext.enabled {
                continue;
            }
            for setting in &ext.settings {
                let key = format!("{}.{}", ext.name, setting.key);
                let value = crate::extension::setting_value(&key, Some(&self.sidebar.root))
                    .unwrap_or_else(|| setting.default.clone());
                let scope = if setting.scope == "workspace" {
                    "工作区"
                } else {
                    "用户"
                };
                items.push(ListItem {
                    title: format!("{}：{}", ext.name, setting.title),
                    detail: format!(
                        "{} = {}（{}）{}",
                        key, value, scope, setting.description
                    ),
                    command: None,
                    path: None,
                    line: None,
                    value: Some(format!("{key}\u{1}{}", setting.scope)),
                });
            }
        }
        if items.is_empty() {
            self.set_error("没有插件设置项：在 textm.json 的 settings 中声明");
            return;
        }
        self.open_list(ListState::new(ListKind::PluginSettings, "插件设置", items));
    }

    pub fn plugin_setting_prompt(&mut self, key: &str, declared_scope: &str) {
        let workspace_has = crate::extension::load_setting_map(
            &crate::extension::workspace_settings_path(&self.sidebar.root),
        )
        .contains_key(key);
        let user_has = crate::extension::load_setting_map(&crate::extension::user_settings_path())
            .contains_key(key);
        let scope = if workspace_has {
            "workspace"
        } else if user_has {
            "user"
        } else {
            declared_scope
        };
        let current = crate::extension::setting_value(key, Some(&self.sidebar.root))
            .unwrap_or_default();
        self.plugin_setting_edit = Some((key.to_string(), scope.to_string()));
        self.open_prompt(
            crate::ui::app::PromptKind::PluginSetting,
            &format!("插件设置 {key}（{scope}）"),
            &current,
        );
    }

    pub fn apply_plugin_setting(&mut self, key: &str, scope: &str, value: &str) {
        match crate::extension::set_setting(key, value, scope, Some(&self.sidebar.root)) {
            Ok(()) => self.set_status(format!("已更新插件设置 {key}")),
            Err(error) => self.set_error(error),
        }
    }

    pub fn open_plugin_market_url_prompt(&mut self) {
        let initial = self.config.plugin_market.clone();
        self.open_prompt(
            crate::ui::app::PromptKind::PluginMarketUrl,
            "插件市场索引地址（GitHub raw / 本地 JSON）",
            &initial,
        );
    }

    /// 插件视图的鼠标滚轮步进。
    pub fn plugin_wheel(&mut self, step: isize) {
        let max = self.plugin_rows().len().saturating_sub(1) as isize;
        self.plugin_selected = (self.plugin_selected as isize + step).clamp(0, max) as usize;
    }

    /// 给状态栏提供当前插件命令的索引。
    pub fn plugin_action_index(&self, command: &str) -> Option<usize> {
        self.plugin_action_ids()
            .iter()
            .position(|id| id == command)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plugin_panel_rows_and_render() {
        let mut app = App::new(crate::config::Config::default(), Vec::new(), false);
        app.config.plugins_enabled = true;
        app.extensions = vec![crate::extension::Extension {
            name: "demo".into(),
            version: "1.0.0".into(),
            description: "示例".into(),
            dir: PathBuf::from("C:/plugins/demo"),
            source: "用户".into(),
            commands: Vec::new(),
            main: None,
            activation: Vec::new(),
            themes: Vec::new(),
            snippets: Vec::new(),
            status_bar: Vec::new(),
            keybindings: Vec::new(),
            menu_commands: Vec::new(),
            settings: Vec::new(),
            enabled: true,
        }];
        app.market = vec![market::MarketPlugin {
            name: "demo".into(),
            title: "示例".into(),
            version: "1.1.0".into(),
            description: String::new(),
            author: String::new(),
            homepage: String::new(),
            download: "owner/demo".into(),
            repo: "owner/demo".into(),
            tags: Vec::new(),
        }];
        app.market_loaded = true;
        app.resize(100, 30);
        app.plugin_panel_focus();
        let rows = app.plugin_rows();
        assert_eq!(rows.len(), 2);
        assert!(rows[1].title.starts_with('↑'));
        let canvas = app.render();
        let text: String = (0..canvas.grid.rows)
            .map(|y| {
                (0..canvas.grid.cols)
                    .filter_map(|x| canvas.grid.get(x, y))
                    .filter(|cell| !cell.cont)
                    .map(|cell| cell.ch)
                    .collect::<String>()
            })
            .collect::<Vec<_>>()
            .join("\n");
        assert!(text.contains("已安装 1"));
    }
}
