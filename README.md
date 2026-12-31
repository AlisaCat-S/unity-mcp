<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-header-dark.png">
    <img alt="MCP for Unity" src="docs/images/logo-header-light.png" width="400">
  </picture>
</p>

<div align="center">

[简体中文](README.md) <img src="docs/images/connector.svg" alt="↔" height="14"> [English](docs/i18n/README-en.md) &nbsp;&nbsp;&nbsp;|&nbsp;&nbsp;&nbsp; [VPM 仓库页](https://alisacat-s.github.io/unity-mcp/) <img src="docs/images/connector.svg" alt="↔" height="14"> [Discord](https://discord.gg/y4p8KfzrN4) <img src="docs/images/connector.svg" alt="↔" height="14"> [Wiki](https://coplaydev.github.io/unity-mcp/)

</div>

## 本分支修改

基于上游 [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp) **`v10.4.1`**，主要改动如下：

<p align="center">
  <img alt="Unity 顶部工具栏 MCP 状态栏" src="docs/images/toolbar-status-bar.png">
</p>

- **Unity 顶部工具栏状态栏**：在主工具栏右侧实时显示服务与连接状态，支持一键启动 / 停止 / 连接、下拉快捷操作，悬停查看启动各阶段耗时，自动适配中英文界面。
- **随项目自动启动**：状态栏下拉菜单提供「随项目自动启动」（关闭 / 本项目 / 全局），打开工程后自动等待初始化与编译完成再启动并连接。
- **提升启动速度**：按版本持久化隔离 Python 运行环境并预编译字节码（最多保留 6 个版本缓存），后续直接启动跳过 `uvx` 解析与联网检查；同时移除冗余依赖与启动期阻塞检查，缓存路径与离线探测结果。
- **VPM（ALCOM / VCC）支持与自动发布**：提供 VPM 包 `com.alisacat.unity-mcp-vrc` 与仓库源 `https://alisacat-s.github.io/unity-mcp/index.json`，自动构建并发布配套 Unity 包与 Python 服务端 wheel。
- **VPM 更新提醒（只读）**：后台定期检查 VPM 新版本，有更新时状态栏浅黄高亮并提示前往 VCC / ALCOM 更新，不在 Unity 内自动修改工程文件。
- **主窗口非阻塞优化**：标签页按需懒加载、折叠面板配置延迟生成、连通性与环境检测异步化，避免卡顿编辑器主线程。

---

## 快速开始

**环境要求：** Unity **2021.3 LTS → 6.x** · Python **3.10+**（[`uv`](https://docs.astral.sh/uv/)）。支持 Claude、Codex、Cursor、VS Code、Windsurf、Cline、Gemini CLI 等任意 MCP 客户端。

1. **安装**
   - **VPM（ALCOM / VCC，推荐用于 VRChat 项目）：** 添加仓库源 `https://alisacat-s.github.io/unity-mcp/index.json`（或打开 [VPM 仓库页](https://alisacat-s.github.io/unity-mcp/)），安装 **MCP for Unity (VRC)**（`com.alisacat.unity-mcp-vrc`）。
   - **Unity Package Manager（Git URL）：** `https://github.com/AlisaCat-S/unity-mcp.git?path=/MCPForUnity#main` &nbsp;_（上游：`https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main`，可替换 `#main` 为 `#v10.4.1` 固定版本，或使用 `openupm add com.coplaydev.unity-mcp`）_
2. **启动与配置** —— 点击 Unity 顶部状态栏的 **启动**，并在 `Window → MCP for Unity → Configure All Detected Clients` 一键配置已安装的客户端。
3. **开始使用** —— 输入 *"在原点创建一个立方体并添加 Rigidbody"*，几秒内即可在场景中生效。

---

## 项目简介

MCP for Unity 通过 [Model Context Protocol](https://modelcontextprotocol.io/introduction) 将 AI 助手接入 Unity 编辑器，支持用自然语言管理资源、操作场景、编辑 C# 脚本、运行测试、性能分析与构建。提供 50 个 MCP 工具入口，免费、MIT 开源。

**[查看完整工具目录 →](https://coplaydev.github.io/unity-mcp/reference/tools)**

<p align="center">
  <img alt="MCP for Unity building a scene" src="docs/images/building_scene.gif">
</p>

<!-- recent-updates:start -->
<details>
<summary><strong>上游最近更新</strong></summary>

* **[v10.4.1](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.1)** (2026-12-30)
* **[v10.4.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.0)** (2026-12-27)
* **[v10.3.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.3.0)** (2026-10-04)
* **[v10.2.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.2.0)** (2026-09-01)
* **[v10.1.2](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.1.2)** (2026-08-02)

完整历史见 [发布说明](https://coplaydev.github.io/unity-mcp/releases)。

</details>
<!-- recent-updates:end -->

---

## 进阶文档

- **多 Unity 实例** — [Multi-Instance Routing](https://coplaydev.github.io/unity-mcp/guides/multi-instance)
- **工具分组（vfx / animation / ui / testing 等）** — [Tool Groups](https://coplaydev.github.io/unity-mcp/guides/tool-groups)
- **v10 迁移说明** — [v10 Migration](https://coplaydev.github.io/unity-mcp/migrations/v10)
- **Roslyn 脚本验证** — [Roslyn Validation](https://coplaydev.github.io/unity-mcp/guides/roslyn)
- **远程服务鉴权** — [Remote Server Auth](https://coplaydev.github.io/unity-mcp/guides/remote-server-auth)

## 社区与贡献

- [Discord](https://discord.gg/y4p8KfzrN4) · [Issues](https://github.com/CoplayDev/unity-mcp/issues) · [Discussions](https://github.com/CoplayDev/unity-mcp/discussions)
- 安全问题请参阅 [SECURITY.md](SECURITY.md)，参与上游贡献请参阅 [CONTRIBUTING.md](CONTRIBUTING.md) 与 [开发文档](https://coplaydev.github.io/unity-mcp/contributing/dev-setup)。

## Star 历史

[![Star History Chart](https://star-history.dera.page/svg?repos=CoplayDev/unity-mcp&type=Date)](https://star-history.dera.page/#CoplayDev/unity-mcp&Date)

## 论文引用

```bibtex
@inproceedings{wu2025mcpunity,
  author    = {Wu, Shutong and Barnett, Justin P.},
  title     = {{MCP-Unity}: {Protocol-Driven} Framework for Interactive {3D} Authoring},
  year      = {2025},
  isbn      = {9798400721366},
  publisher = {Association for Computing Machinery},
  address   = {New York, NY, USA},
  url       = {https://doi.org/10.1145/3757376.3771417},
  doi       = {10.1145/3757376.3771417},
  series    = {SA Technical Communications '25}
}
```

## 上游说明与免责声明

上游项目由 [Aura](https://www.tryaura.dev/) 赞助与维护（另提供开源自动测试工具 [Autopilot](https://github.com/ramenvr/autopilot)）。本项目为免费开源的 Unity 编辑器工具，与 Unity Technologies 无关。

---

**许可证：** MIT — 见 [LICENSE](LICENSE)。
