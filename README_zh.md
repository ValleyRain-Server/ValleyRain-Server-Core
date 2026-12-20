<div align="center">

<h1>ValleyRain · 谷雨端</h1>

<p>
  <strong>把星露谷搬到服务器上</strong> — 房主下线，农场照常运转，随时连入。<br/>
  <sub>无需 Steam 账号或客户端 · 永久开源免费 · 喜欢游戏请支持正版</sub>
</p>

<p>
  <a href="https://github.com/ValleyRain-Server/ValleyRain-Server-Core/releases?q=v0."><b>服务端发行版</b></a>
  &nbsp;·&nbsp;
  <a href="docs/project-overview.md">使用文档</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-api.md">插件 API</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-capabilities.md">插件能力</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-development-guide.md">开发规范</a>
  &nbsp;·&nbsp;
  <a href="docs/smapi-mod-support.md">SMAPI mod</a>
  &nbsp;·&nbsp;
  <a href="docs/wiki/index.html">Wiki</a>
  &nbsp;·&nbsp;
  <a href="NOTICE">版权说明</a>
</p>

<p>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache%202.0-6B4423?style=flat-square" alt="License" /></a>
  <a href="README.md"><img src="https://img.shields.io/badge/Lang-English-2F363D?style=flat-square" alt="English" /></a>
  <img src="https://img.shields.io/badge/QQ%E7%BE%A4-1137018602-12B7F5?style=flat-square" alt="QQ 群 1137018602" />
</p>

</div>

---

### 特性

<div align="center">

<table>
  <tr>
    <th align="left">
      0.9.13-alpha · 原生无头服务端 + WebUI + mod 市场 + 多实例面板/TUI &nbsp;
      <img src="https://img.shields.io/badge/活跃开发-实验性-4F7942?style=flat-square" valign="middle" alt="实验性" />
    </th>
  </tr>
  <tr>
    <td valign="top">
      <p><b>把星露谷 1.6.15 跑成纯控制台程序，同时带 WebUI、插件系统和 SMAPI mod 市场。</b></p>
      <ul>
        <li><b>无头运行</b>：不跑游戏画面与渲染，低内存占用，无人在线时自动暂停游戏时间</li>
        <li><b>仅支持 Windows</b>：Windows Server Core 与普通 Windows，x64 / ARM64</li>
        <li><b>WebUI</b>：概览、控制台、日志、玩家、插件、SMAPI mod 市场、服务器管理、设置与内置 Wiki；支持一键重启</li>
        <li><b>插件系统</b>：<code>.vsp</code> 包、权限、依赖图、热重载、配置与示例</li>
        <li><b>SMAPI mod</b>：加载 SMAPI mod；Forge / Nexus 市场；免 Key 浏览；NXM 链接（免费 Nexus Key）安装；签名 CDN 直链完全免 Key 安装；回收站</li>
        <li><b>多实例与独立面板</b>：<code>ValleyRain.exe --panel</code> 单独启动管理面板（默认 <code>http://127.0.0.1:24640/</code>），可创建、复制、启动、停止、重启、删除实例并查看日志；每个实例隔离在 <code>instances/&lt;id&gt;/</code> 下，拥有独立的游戏端口、WebUI 端口、mod、插件、存档与日志</li>
        <li><b>实例 WebUI 统一入口</b>：面板端口下的 <code>/i/&lt;id&gt;/</code> 托管每个实例的完整 WebUI；实例运行时反向代理到实例 RemoteApi，停止时由面板直接实现离线 API（配置、mod、插件、日志、存档、备份、访问控制、存储清理等仍可使用，并可在页面里直接启动实例）</li>
        <li><b>多实例主控 TUI</b>：<code>ValleyRain.exe --panel --tui</code> 在终端里以全屏仪表盘管理所有实例（启停、重启、删除、新建、复制、日志），面板拉起的实例子进程自动带 <code>--no-tui</code> 不抢终端</li>
        <li><b>发行包</b>：win-x64 / win-arm64 自包含构建，包含 Content、webui、frp 与运行时依赖，不带实例插件和 mod</li>
      </ul>
      <p>
        <a href="docs/project-overview.md"><b>项目总览与构建文档 →</b></a>
        &nbsp;·&nbsp;
        <a href="docs/smapi-mod-support.md">SMAPI mod 支持</a>
        &nbsp;·&nbsp;
        <a href="docs/wiki/index.html">Wiki</a>
      </p>
    </td>
  </tr>
</table>

</div>

---

### 快速开始

1. 从 [服务端发行版](https://github.com/ValleyRain-Server/ValleyRain-Server-Core/releases?q=v0.) 下载 `ValleyRain-win-x64.zip`（或 `ValleyRain-win-arm64.zip`）。
2. 解压后运行 `ValleyRain.exe --panel` 单独启动多实例面板（默认 `http://127.0.0.1:24640/`，可在 `panel.json` 修改端口与 Token），也可以加 `--tui` 进入终端主控界面；在面板中创建/启动实例，或直接运行 `ValleyRain.exe --watchdog` 启动默认实例。
3. 旧版根目录下的单实例数据会在首次启动时自动迁入 `instances/default/`；新实例位于 `instances/<id>/`，各自拥有独立的 `config.json`、`mods/`、`plugins/`、`saves/`、`logs/` 与端口，`Content/`、`webui/`、`frp/` 由所有实例共用。
4. 通过面板端口打开实例 WebUI：`http://127.0.0.1:24640/i/<id>/`（实例未启动也可以打开，离线管理配置/mod/插件/日志/存档/备份等）。
5. 把 SMAPI mod 放到 `instances/<id>/mods/`，把谷雨端插件（`.vsp`）放到 `instances/<id>/plugins/`。

---

### 社区与反馈

欢迎在本仓库提交 Issue 和 Pull Request；本仓库只维护无头服务端本身。

- QQ 群：`1137018602`
- 安装配置、mod 兼容反馈和版本公告都欢迎在群里交流。

---

### 致谢、协议与支持

感谢 [Stardew Valley](https://www.stardewvalley.net) 带来的好游戏，以及 [SMAPI](https://github.com/Pathoschild/StardewModdingAPI) 社区的启发。

项目基于 [Apache License 2.0](LICENSE) 开源。

本项目基于 [Lixeer/ValleyServer](https://github.com/Lixeer/ValleyServer) 修改，遵循 [Apache License 2.0](LICENSE) 开源；原始代码版权归 Lixeer 及贡献者所有，修改说明见 [NOTICE](NOTICE)。

`src/ValleyRain/deps/` 下的 `Stardew Valley.dll` 等游戏程序集与第三方二进制版权归各自所有者所有，不属于 Apache-2.0 授权范围，仅用于构建与运行本项目；请自行确保拥有合法的游戏副本。
