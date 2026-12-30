<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../images/logo-header-dark.png">
    <img alt="MCP for Unity" src="../images/logo-header-light.png" width="400">
  </picture>
</p>

<div align="center">

[English](../../README.md) <img src="../images/connector.svg" alt="↔" height="14"> [简体中文](README-zh.md) &nbsp;&nbsp;&nbsp;|&nbsp;&nbsp;&nbsp; [Discord](https://discord.gg/y4p8KfzrN4) <img src="../images/connector.svg" alt="↔" height="14"> [Wiki](https://coplaydev.github.io/unity-mcp/)

#### 由 [Aura](https://www.tryaura.dev/) 荣誉赞助并维护 —— 面向 Unreal 与 Unity 的 AI 助手。
##### 别错过 [Godot AI](https://github.com/hi-godot/godot-ai) 🤖，MCP for Unity 团队推出的全新开源项目！

</div>

<p align="center">MCP for Unity 通过 <a href="https://modelcontextprotocol.io/introduction">Model Context Protocol</a> 把 Claude、Cursor、VS Code、本地大模型等 AI 助手接入 Unity 编辑器，让它们直接帮你管理资源、搭场景、写脚本、跑测试，把开发流程里的重复活儿都包了。</p>

<p align="center">
  <img alt="MCP for Unity building a scene" src="../images/building_scene.gif">
</p>

---

## 本分支改进内容（`AlisaCat-S/unity-mcp`）

本分支基于上游 [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp)（**当前上游基线：`v10.4.1`**）进行定制与优化，主要改动包括：

- **ALCOM / VCC（VPM）打包与自动发布**
  - 提供 VPM 包 `com.alisacat.unity-mcp-vrc` 与 GitHub Pages 仓库列表：`https://alisacat-s.github.io/unity-mcp/index.json`（支持一键添加到 ALCOM / VCC）。
  - 通过 GitHub Actions（`.github/workflows/vpm-publish.yml` 与 `scripts/build_vpm_release.py`）在推送到 `main` 时自动构建 Unity VPM `.zip` 与对应版本的 Python 服务端 `.whl`，自动创建 GitHub Release 并更新 VPM 索引页。
- **本地服务启动加速**
  - 新增按版本隔离的持久化 Python 运行环境（`LocalServerRuntime`），首次安装时预编译字节码（`--compile-bytecode`），后续启动直接运行 `mcp-for-unity`，跳过 `uvx` 解析与联网检查；版本升级时自动切换到新缓存目录。
  - 优化 Python 服务端启动路径（`Server/src/main.py`、`Server/pyproject.toml`）：默认关闭 FastMCP 的阻塞式 PyPI 更新检查、ASCII 启动横幅与 Rich 日志开销，HTTP 模式下跳过旧版 TCP 端口扫描，移除未使用的 `fastapi` 依赖。
  - 将 `uvx --offline` 缓存探测与路径查找改为非阻塞 + TTL 缓存（`AssetPathUtility`、`PathResolverService`），避免卡住 Unity 主线程。
- **Unity 主工具栏状态栏（`McpToolbarStatusBar`）**
  - 在 Unity 编辑器主工具栏右侧（Undo / Search / Layers / Layout 左侧）集成原生风格状态栏，自动适配中英文编辑器界面。
  - 支持一键启动 / 停止 / 连接、实时展示启动阶段进度，并通过下拉菜单提供打开主窗口、重启服务、检查更新、打开日志等快捷操作。
  - 启动完成后，鼠标悬停在状态栏上可查看**本次启动各阶段耗时明细**（环境准备、缓存检查、组件下载/安装、启动服务、等待就绪、建立连接）以及当前更新检查状态。
- **VPM 更新检查与后台自动更新**
  - 后台非阻塞检查 VPM 列表（`index.json`），检测到新版本时状态栏前半段以浅黄色高亮提示。
  - 对于标准 VPM 安装（`Packages/com.alisacat.unity-mcp-vrc`），检测到新版本后自动在后台下载更新包、校验 SHA-256、暂存新版本并提前准备好对应版本的 Python 服务端运行环境；更新过程中状态栏显示 **“正在更新…”**，完成后显示 **“等待重启”**，并在菜单中提供 **“重启编辑器以生效”**。
  - 在 Unity 退出或重启时原子替换包文件并同步更新 `Packages/vpm-manifest.json`，不打断当前编辑或运行状态。
- **主窗口性能与非阻塞交互修复**
  - `MCPForUnityEditorWindow` 标签页改为按需懒加载，折叠面板内的手动命令与配置片段改为展开时生成，本地服务连通性探测与 `uvx` 校验全面异步化，打开主窗口与日常操作不再阻塞主线程。

---

<details>
<summary><strong>最近更新</strong></summary>

* **[v10.4.1](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.1)**（2026-12-30）
* **[v10.4.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.0)**（2026-12-27）
* **[v10.3.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.3.0)**（2026-10-04）
* **[v10.2.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.2.0)**（2026-09-01）
* **[v10.1.2](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.1.2)**（2026-08-02）

完整更新历史见 [发布说明](https://coplaydev.github.io/unity-mcp/releases)。

</details>

---

## 它能做什么

用自然语言从任意 MCP 客户端操作 Unity 编辑器：搭场景、建 GameObject、写改 C# 脚本、调材质和着色器、跑测试、看性能、出包。50 个 MCP 工具入口，任意客户端可用，免费、MIT 开源。

**[查看完整工具目录 →](https://coplaydev.github.io/unity-mcp/reference/tools)**

---

## 快速开始

**环境要求：** Unity **2021.3 LTS → 6.x** · Python **3.10+**（用 [`uv`](https://docs.astral.sh/uv/) 管理）。兼容**任意 MCP 客户端**——Claude Desktop 与 Claude Code、Cursor、VS Code、Windsurf、Cline、Gemini CLI 等等。

1. **安装**
   - **VPM（ALCOM / VCC，推荐用于 VRChat 项目）：** 添加仓库地址 `https://alisacat-s.github.io/unity-mcp/index.json`（或打开 [VPM 仓库页](https://alisacat-s.github.io/unity-mcp/)），安装 **MCP for Unity (VRC)**（`com.alisacat.unity-mcp-vrc`）。
   - **Unity Package Manager（Git URL）：** `https://github.com/AlisaCat-S/unity-mcp.git?path=/MCPForUnity#main` &nbsp;_（上游版本：`https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main`，如需固定到 `10.4.1` 可将 `#main` 换成 `#v10.4.1`，或使用 `openupm add com.coplaydev.unity-mcp`）_
2. **配置客户端** —— `Window → MCP for Unity → Configure All Detected Clients`，一键搞定所有检测到的客户端；也可以直接在 Unity 顶部工具栏点击 **启动**。
3. **发个提示试试** —— *"在原点放一个立方体，加个 Rigidbody。"* 立方体几秒就出现在场景里了。

<details>
<summary><strong>手动配置</strong></summary>

如果自动配置不生效，把下面的内容加到你的 MCP 客户端配置文件里：

**HTTP（默认 —— 适用于 Claude Desktop、Cursor、Windsurf）：**
```json
{
  "mcpServers": {
    "unityMCP": {
      "url": "http://localhost:8080/mcp"
    }
  }
}
```

**VS Code：**
```json
{
  "servers": {
    "unityMCP": {
      "type": "http",
      "url": "http://localhost:8080/mcp"
    }
  }
}
```

<details>
<summary>Stdio 配置（uvx）</summary>

**macOS/Linux：**
```json
{
  "mcpServers": {
    "unityMCP": {
      "command": "uvx",
      "args": ["--from", "mcpforunityserver", "mcp-for-unity", "--transport", "stdio"]
    }
  }
}
```

**Windows：**
```json
{
  "mcpServers": {
    "unityMCP": {
      "command": "C:/Users/YOUR_USERNAME/AppData/Local/Microsoft/WinGet/Links/uvx.exe",
      "args": ["--from", "mcpforunityserver", "mcp-for-unity", "--transport", "stdio"]
    }
  }
}
```
</details>
</details>

---

<details>
<summary><strong>多个 Unity 实例</strong></summary>

MCP for Unity 支持同时开多个 Unity 编辑器实例。想把操作定向到某个实例：

1. 让大模型读一下 `unity_instances` 资源
2. 用 `set_active_instance` 传入 `Name@hash`（比如 `MyProject@abc123`）
3. 之后所有工具调用都会走这个实例
</details>

<details>
<summary><strong>Roslyn 脚本验证（进阶）</strong></summary>

想用能查出未定义命名空间、类型和方法的 **Strict** 验证：

1. 装 [NuGetForUnity](https://github.com/GlitchEnzo/NuGetForUnity)
2. `Window > NuGet Package Manager` → 安装 `Microsoft.CodeAnalysis` v5.0
3. 再装 `SQLitePCLRaw.core` 和 `SQLitePCLRaw.bundle_e_sqlite3` v3.0.2
4. 在 `Player Settings > Scripting Define Symbols` 里加上 `USE_ROSLYN`
5. 重启 Unity

  <details>
  <summary>手动安装 DLL（NuGetForUnity 用不了时）</summary>

  1. 从 [NuGet](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/) 下载 `Microsoft.CodeAnalysis.CSharp.dll` 及其依赖
  2. 把 DLL 放进 `Assets/Plugins/`
  3. 确认 .NET 兼容性设置正确
  4. 在 Scripting Define Symbols 里加上 `USE_ROSLYN`
  5. 重启 Unity
  </details>
</details>

<details>
<summary><strong>故障排除</strong></summary>

* **Unity Bridge 连不上：** 看一下 `Window > MCP for Unity` 的状态，重启 Unity
* **服务器起不来：** 确认 `uv --version` 能跑，并看看终端报错
* **客户端连不上：** 确认 HTTP 服务在运行，且 URL 和你的配置一致

**详细配置指南：**
* [Fix Unity MCP and Cursor, VSCode & Windsurf](https://github.com/CoplayDev/unity-mcp/wiki/1.-Fix-Unity-MCP-and-Cursor,-VSCode-&-Windsurf) —— uv/Python 安装、PATH 问题
* [Fix Unity MCP and Claude Code](https://github.com/CoplayDev/unity-mcp/wiki/2.-Fix-Unity-MCP-and-Claude-Code) —— Claude CLI 安装
* [Common Setup Problems](https://github.com/CoplayDev/unity-mcp/wiki/3.-Common-Setup-Problems) —— macOS dyld 错误、常见问题

还是搞不定？[提个 Issue](https://github.com/CoplayDev/unity-mcp/issues) 或者 [来 Discord 问](https://discord.gg/y4p8KfzrN4)
</details>

<details>
<summary><strong>参与贡献</strong></summary>

开发环境配置见 [README-DEV.md](../development/README-DEV.md)，自定义工具见 [CUSTOM_TOOLS.md](../reference/CUSTOM_TOOLS.md)。

1. Fork → 开 issue → 建分支（`feature/your-idea`）→ 改 → 提 PR
</details>

<details>
<summary><strong>遥测与隐私</strong></summary>

匿名、注重隐私的遥测（不收集代码、项目名或任何个人数据），用 `DISABLE_TELEMETRY=true` 就能关掉。详见 [TELEMETRY.md](../reference/TELEMETRY.md)。
</details>

---

**许可证：** MIT —— 见 [LICENSE](../../LICENSE) | **需要帮助？** [Discord](https://discord.gg/y4p8KfzrN4) | [Issues](https://github.com/CoplayDev/unity-mcp/issues)

---

## Star 历史

[![Star History Chart](https://star-history.dera.page/svg?repos=CoplayDev/unity-mcp&type=Date)](https://star-history.dera.page/#CoplayDev/unity-mcp&Date)

<details>
<summary><strong>论文引用</strong></summary>
如果 MCP for Unity 对你的研究有帮助，欢迎引用我们！

```bibtex
@inproceedings{10.1145/3757376.3771417,
author = {Wu, Shutong and Barnett, Justin P.},
title = {MCP-Unity: Protocol-Driven Framework for Interactive 3D Authoring},
year = {2025},
isbn = {9798400721366},
publisher = {Association for Computing Machinery},
address = {New York, NY, USA},
url = {https://doi.org/10.1145/3757376.3771417},
doi = {10.1145/3757376.3771417},
series = {SA Technical Communications '25}
}
```
</details>

## Aura 的 Unity AI 工具

Aura 出品两款 Unity AI 工具：
- **MCP for Unity** —— MIT 许可证，免费开源。
- **Aura for Unity** —— 面向游戏开发者的高级 Unity/Unreal AI 助手。

## 免责声明

本项目是一个免费开源的 Unity 编辑器工具，与 Unity Technologies 无关。
