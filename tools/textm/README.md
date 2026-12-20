<div align="center">
  <h1>Textm</h1>
  <p><strong>Server Core 上的文本 / Word / Excel 编辑器，TUI 与 GUI 双形态，单 exe。</strong></p>
  <p>
    <a href="https://github.com/Server-Core-Mananger/Textm/stargazers"><img src="https://img.shields.io/github/stars/Server-Core-Mananger/Textm?style=flat-square&color=e3b341" alt="stars"></a>
    <img src="https://img.shields.io/badge/language-Rust-dea584?style=flat-square" alt="rust">
    <img src="https://img.shields.io/badge/binary-single%20exe-2ea043?style=flat-square" alt="single exe">
    <img src="https://img.shields.io/badge/platform-Windows%20Server%202016%2B-0078d4?style=flat-square" alt="platform">
  </p>
</div>

## 是什么

Server Core 上没有记事本、没有 Office。`Textm` 把代码编辑、Word 文档、Excel 表格放进同一个单文件程序：既能跑在纯终端里（TUI），也能在补全图形环境后开窗口（GUI）。

除插件用的纯 Rust JS 引擎 Boa 外，不引入第三方依赖；字体、渲染、正则、编码转换全部自己实现。

## 特性

- **双形态**：同一套状态机驱动 TUI 与 GUI
- **文档格式**：`.docx` 读写与版式渲染，`.xlsx` 表格编辑与公式
- **代码编辑**：26 种内置语言高亮、自定义语言扩展、代码片段、折叠、多光标
- **查找替换**：自研正则（捕获组、`$1` 展开）、行级 diff
- **编码**：UTF-8 / GBK / UTF-16 自动识别与转换
- **开箱即编辑**：打开文件直接输入，`Ctrl+S` 保存；需要防误改时在设置里开启「打开文件默认审阅」，按 `Shift+W` 进入编辑、`Esc` 退出
- **极简界面**：默认只留菜单、标签、编辑区和底部彩色帮助栏；活动栏 / 资源管理器 / 面包屑 / 小地图按需开启
- **文件浏览器**：`Ctrl+O` 切换左侧目录树，`Enter` 打开、`Backspace` 回上级；`Alt+M` 打开完整文件选择器
- **协作能力**：LSP 客户端、任务自动发现与测试汇总、SSH 远端文件树 / 远端终端、远程文件
- **插件**：内嵌 Boa，JS 扩展 API（状态栏 / 菜单 / 键位 / 设置 / 装饰 / 诊断），
  侧栏插件市场支持 GitHub 仓库与 ZIP 安装

## 运行

```powershell
cargo build --release
.\target\release\textm.exe --help
```

TUI 模式直接在当前终端打开；GUI 模式需要可用的图形环境，Server Core 上先按主项目的 FOD 方案补齐（见 [安装文档](https://server-core-mananger.github.io/wiki/scm/install/)）。

## 目录结构

```text
src/
  core/          文档、编码、高亮、折叠、正则、搜索、diff、vim
  ui/            应用状态机、编辑器、主题、远程 / 插件面板、图标
  render/        网格与画布
  market.rs      插件市场索引、GitHub / ZIP 安装
  word/          docx 版式：模型、度量、排版
  xlsx/          表格、公式、样式
  lsp/           LSP 客户端与 JSON
  platform/      Win32、控制台、剪贴板、日志
  plugin/        JS 插件（Boa）
  docx.rs        docx 容器读写
```

## 相关项目

- [Server-core-manager](https://github.com/Server-Core-Mananger/Server-core-manager)：Server Core 图形化管理工具
- [scterm](https://github.com/Server-Core-Mananger/scterm)：终端多路复用
- [TuiMonitor](https://github.com/Server-Core-Mananger/TuiMonitor)：`scm-top` 资源监控
- [craftdock](https://github.com/Server-Core-Mananger/craftdock)：Minecraft 服务器管理器

官网与文档：<https://server-core-mananger.github.io/projects/textm/>
