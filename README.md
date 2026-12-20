<div align="center">

<h1>ValleyRain</h1>

<p>
  <strong>Move Stardew Valley onto a server</strong> — the farm stays online and joinable anytime, even when the host is away.<br/>
  <sub>No Steam account or client required · Free and open source forever · Please support the official game</sub>
</p>

<p>
  <a href="https://github.com/ValleyRain-Server/ValleyRain-Server-Core/releases?q=v0."><b>Server Releases</b></a>
  &nbsp;·&nbsp;
  <a href="docs/project-overview.md">Documentation</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-api.md">Plugin API</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-capabilities.md">Capabilities</a>
  &nbsp;·&nbsp;
  <a href="docs/plugin-development-guide.md">Dev Guide</a>
  &nbsp;·&nbsp;
  <a href="docs/smapi-mod-support.md">SMAPI Mods</a>
  &nbsp;·&nbsp;
  <a href="docs/wiki/index.html">Wiki</a>
  &nbsp;·&nbsp;
  <a href="NOTICE">Legal Notice</a>
</p>

<p>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache%202.0-6B4423?style=flat-square" alt="License" /></a>
  <a href="README_zh.md"><img src="https://img.shields.io/badge/Lang-%E7%AE%80%E4%BD%93%E4%B8%AD%E6%96%87-2F363D?style=flat-square" alt="简体中文" /></a>
  <img src="https://img.shields.io/badge/QQ%E7%BE%A4-1137018602-12B7F5?style=flat-square" alt="QQ 群 1137018602" />
</p>

</div>

---

### Features

<div align="center">

<table>
  <tr>
    <th align="left">
      0.9.13-alpha · Native Headless Server + WebUI + Mod Market + Multi-Instance Panel/TUI &nbsp;
      <img src="https://img.shields.io/badge/Active%20Dev-Experimental-4F7942?style=flat-square" valign="middle" alt="Experimental" />
    </th>
  </tr>
  <tr>
    <td valign="top">
      <p><b>Run Stardew Valley 1.6.15 as a pure console application, with a WebUI, plugin system and SMAPI mod market.</b></p>
      <ul>
        <li><b>Headless &amp; lean</b>: no GUI or rendering; low memory usage, automatically pausing game time when nobody is online</li>
        <li><b>Windows only</b>: Windows Server Core and desktop Windows, x64 / ARM64</li>
        <li><b>WebUI</b>: dashboard, console, logs, players, plugins, SMAPI mod market, server management, settings and a built-in Wiki; one-click restart</li>
        <li><b>Plugin system</b>: <code>.vsp</code> packages, permissions, dependency graph, hot reload, config and samples</li>
        <li><b>SMAPI mods</b>: load SMAPI mods; Forge / Nexus market; keyless browsing; NXM install with a free Nexus API key; signed CDN direct-link install without any API key; recycle bin for disabled or replaced mods</li>
        <li><b>Multi-instance &amp; standalone panel</b>: run <code>ValleyRain.exe --panel</code> to start the management panel alone (default <code>http://127.0.0.1:24640/</code>); create, clone, start, stop, restart, delete instances and tail logs. Every instance lives in <code>instances/&lt;id&gt;/</code> with its own game port, WebUI port, mods, plugins, saves and logs</li>
        <li><b>Unified instance WebUI</b>: the panel port hosts every instance's full WebUI under <code>/i/&lt;id&gt;/</code>; while running it reverse-proxies to the instance RemoteApi, and while stopped the panel serves an offline API (config, mods, plugins, logs, saves, backups, access control and storage cleanup still work, and the instance can be started from the page)</li>
        <li><b>Multi-instance master TUI</b>: <code>ValleyRain.exe --panel --tui</code> manages all instances from a full-screen terminal dashboard (start, stop, restart, delete, create, clone, logs); instance processes spawned by the panel get <code>--no-tui</code> so they never fight over the console</li>
        <li><b>Release packages</b>: win-x64 / win-arm64 self-contained builds with Content, webui, frp and runtime dependencies; no instance plugins or mods</li>
      </ul>
      <p>
        <a href="docs/project-overview.md"><b>Project Overview &amp; Build Docs →</b></a>
        &nbsp;·&nbsp;
        <a href="docs/smapi-mod-support.md">SMAPI Mod Support</a>
        &nbsp;·&nbsp;
        <a href="docs/wiki/index.html">Wiki</a>
      </p>
    </td>
  </tr>
</table>

</div>

---

### Quick Start

1. Download `ValleyRain-win-x64.zip` (or `ValleyRain-win-arm64.zip`) from [Server Releases](https://github.com/ValleyRain-Server/ValleyRain-Server-Core/releases?q=v0.).
2. Extract the archive and run `ValleyRain.exe --panel` to start the multi-instance panel alone (default `http://127.0.0.1:24640/`, port and token configurable in `panel.json`), or add `--tui` for the terminal master dashboard. Create/start instances there, or run `ValleyRain.exe --watchdog` directly to start the default instance.
3. Legacy single-instance data in the program root is migrated automatically into `instances/default/` on first start. Each instance lives in `instances/<id>/` with its own `config.json`, `mods/`, `plugins/`, `saves/`, `logs/` and ports; `Content/`, `webui/` and `frp/` are shared.
4. Open an instance's WebUI through the panel port: `http://127.0.0.1:24640/i/<id>/` (works even while the instance is stopped, with offline config/mod/plugin/log/save/backup management).
5. Put SMAPI mods in `instances/<id>/mods/` and ValleyRain plugins (`.vsp`) in `instances/<id>/plugins/`.

---

### Community & Feedback

Issues and pull requests are welcome in this repository; this tree maintains only the headless server itself.

- QQ group: `1137018602`
- For setup help, mod compatibility reports and release announcements, join the QQ group above.

---

### Credits, License & Support

Thanks to [Stardew Valley](https://www.stardewvalley.net) for creating such a wonderful game, and to [SMAPI](https://github.com/Pathoschild/StardewModdingAPI) for inspiration.

This project is open source under the [Apache License 2.0](LICENSE).

ValleyRain is based on [Lixeer/ValleyServer](https://github.com/Lixeer/ValleyServer) and is distributed under the [Apache License 2.0](LICENSE). The original code remains copyright Lixeer and its contributors; see [NOTICE](NOTICE) for the list of changes.

The Stardew Valley game assemblies and third-party binaries under `src/ValleyRain/deps/` remain the property of their respective owners and are not covered by the Apache License 2.0. They are included only to build and run this project; make sure you hold a valid game license where required.
