<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-header-dark.png">
    <img alt="MCP for Unity" src="docs/images/logo-header-light.png" width="400">
  </picture>
</p>

<div align="center">

[English](README.md) <img src="docs/images/connector.svg" alt="↔" height="14"> [简体中文](docs/i18n/README-zh.md) &nbsp;&nbsp;&nbsp;|&nbsp;&nbsp;&nbsp; [Discord](https://discord.gg/y4p8KfzrN4) <img src="docs/images/connector.svg" alt="↔" height="14"> [Wiki](https://coplaydev.github.io/unity-mcp/)

#### Proudly sponsored and maintained by [Aura](https://www.tryaura.dev/) — the AI assistant for Unreal & Unity.
##### Now you can automate playtesting with [Autopilot](https://github.com/ramenvr/autopilot), the new open-source game tester.

</div>

<p align="center"><b>Create your Unity apps with LLMs.</b> MCP for Unity bridges AI assistants — Claude, Codex, VS Code, local LLMs, and more — with your Unity Editor via <a href="https://modelcontextprotocol.io/introduction">Model Context Protocol</a>. Give your LLM the tools to manage assets, control scenes, edit scripts, run tests, and automate your game dev workflows.</p>

<p align="center">
  <img alt="MCP for Unity building a scene" src="docs/images/building_scene.gif">
</p>

---

## Fork Changes (`AlisaCat-S/unity-mcp`)

This fork is based on [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp) (**Current upstream baseline: `v10.4.1`**) and focuses on VRChat / VPM (ALCOM & VCC) distribution, faster local server startup, and a non-blocking Unity Editor toolbar workflow:

- **ALCOM / VCC (VPM) Packaging & Automated Releases**
  - Distributed as VPM package `com.alisacat.unity-mcp-vrc` via GitHub Pages listing: `https://alisacat-s.github.io/unity-mcp/index.json`
  - Automated GitHub Actions workflow (`.github/workflows/vpm-publish.yml` & `scripts/build_vpm_release.py`) builds both the Unity VPM `.zip` and a version-matched Python server `.whl` on push to `main`, publishes GitHub Releases, and updates the VPM listing automatically.
- **Local Server Startup Acceleration**
  - Persistent per-version Python runtime (`LocalServerRuntime`) installed once with precompiled bytecode (`--compile-bytecode`), so subsequent launches execute `mcp-for-unity` directly without `uvx` resolution or network checks; upgrading versions automatically switches to a fresh version-keyed runtime directory.
  - Python server optimizations (`Server/src/main.py`, `Server/pyproject.toml`): disables FastMCP's blocking PyPI update check, ASCII banner, and Rich logging overhead by default; skips legacy stdio TCP port scanning when running in HTTP mode; removes the unused `fastapi` dependency.
  - Non-blocking `uvx --offline` cache probe (`python -c "import sys"`) with TTL caching and cached `uvx` / Claude CLI path resolution (`PathResolverService`).
- **Unity Main Toolbar Status Bar (`McpToolbarStatusBar`)**
  - Native Unity Editor main toolbar control (positioned left of Undo History / Search / Layers / Layout) supporting both Chinese and English Unity Editor locales.
  - Displays live server & session status, real-time startup stages, one-click Start / Stop / Connect, and a dropdown menu (Open MCP Window, Restart Server, Check for Updates, Open Server Log).
  - Hover tooltip shows the **per-stage startup timing breakdown** (environment setup, cache check, download/install, server launch, readiness wait, session connect) after startup completes, along with current update check status.
- **VPM Update Checks & Background Auto-Update**
  - Non-blocking background update checks against the VPM listing (`index.json`) with a soft light-yellow highlight on the status bar when an update is available.
  - For embedded VPM installations (`Packages/com.alisacat.unity-mcp-vrc`), automatically downloads the VPM package `.zip`, verifies its SHA-256 checksum, stages it safely, and pre-installs the matching Python server wheel into its new runtime cache directory while displaying `Updating…` (`正在更新…`) in the status bar.
  - Once ready, switches the status bar to `Restart needed` (`等待重启`) with a `Restart Editor to Apply` menu action; applies the staged package atomically on Unity exit while keeping `Packages/vpm-manifest.json` in sync (never interrupts active editing or Play Mode).
- **Non-Blocking Editor Window UX**
  - Lazy tab creation in `MCPForUnityEditorWindow` (builds only the active tab on open), deferred manual command/configuration snippet generation when foldouts are collapsed, and asynchronous TCP reachability & `uvx` validation so the Unity main thread never stalls.

---

<!-- recent-updates:start -->
<details>
<summary><strong>Recent Updates</strong></summary>

* **[v10.4.1](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.1)** (2026-12-30)
* **[v10.4.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.0)** (2026-12-27)
* **[v10.3.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.3.0)** (2026-10-04)
* **[v10.2.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.2.0)** (2026-09-01)
* **[v10.1.2](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.1.2)** (2026-08-02)

Full history: [Release Notes](https://coplaydev.github.io/unity-mcp/releases).

</details>
<!-- recent-updates:end -->

---

## What it does

Control the Unity Editor in natural language from any MCP client — create scenes & GameObjects, edit C# scripts, manage assets, run tests, profile, and build. 50 focused MCP tool entrypoints, any client, free & MIT.

**[Browse the full tool catalog →](https://coplaydev.github.io/unity-mcp/reference/tools)**

---

## Quickstart

**Requirements:** Unity **2021.3 LTS → 6.x** · Python **3.10+** (via [`uv`](https://docs.astral.sh/uv/)). Works with **any MCP client** — Claude Desktop & Code, Cursor, VS Code, Windsurf, Cline, Gemini CLI, and more.

1. **Install**
   - **VPM (ALCOM / VCC — Recommended for VRChat projects):** Add repository `https://alisacat-s.github.io/unity-mcp/index.json` (or open the [VPM listing page](https://alisacat-s.github.io/unity-mcp/)) and install **MCP for Unity (VRC)** (`com.alisacat.unity-mcp-vrc`).
   - **Unity Package Manager (Git URL):** `https://github.com/AlisaCat-S/unity-mcp.git?path=/MCPForUnity#main` &nbsp;_(or upstream: `https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main`, replace `#main` with `#v10.4.1` to pin a release, or use `openupm add com.coplaydev.unity-mcp`)_
2. **Configure** — `Window → MCP for Unity → Configure All Detected Clients`, or click **Start** directly on the Unity main toolbar status bar.
3. **Prompt** — *"Create a cube at the origin and add a Rigidbody."* The cube appears in seconds.

---

## Community

- [Discord](https://discord.gg/y4p8KfzrN4) — chat with maintainers and other contributors
- [Issues](https://github.com/CoplayDev/unity-mcp/issues) — bugs and feature requests
- [Discussions](https://github.com/CoplayDev/unity-mcp/discussions) — design ideas and broader questions
- Security: see [SECURITY.md](SECURITY.md) for private reporting

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Branch off `beta`, not `main`. The full dev setup, testing, and release process live in the [Contributing](https://coplaydev.github.io/unity-mcp/contributing/dev-setup) docs.

## Advanced

- **Multiple Unity instances** — [Multi-Instance Routing](https://coplaydev.github.io/unity-mcp/guides/multi-instance)
- **Tool groups (vfx / animation / ui / testing / etc.)** — [Tool Groups](https://coplaydev.github.io/unity-mcp/guides/tool-groups)
- **v10 asset generation and upgrade notes** — [v10 Migration](https://coplaydev.github.io/unity-mcp/migrations/v10)
- **Roslyn script validation** — [Roslyn Validation](https://coplaydev.github.io/unity-mcp/guides/roslyn)
- **Remote-hosted server with auth** — [Remote Server Auth](https://coplaydev.github.io/unity-mcp/guides/remote-server-auth)

## Star History

[![Star History Chart](https://star-history.dera.page/svg?repos=CoplayDev/unity-mcp&type=Date)](https://star-history.dera.page/#CoplayDev/unity-mcp&Date)

## Citation

If MCP for Unity helped your research, please cite it.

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

## Unity AI Tools by Aura

Aura offers 2 AI tools for Unity:
- **MCP for Unity** is available freely under the MIT license.
- **Aura for Unity** is a premium Unity/Unreal AI assistant built for game devs.

## Disclaimer

This project is a free and open-source tool for the Unity Editor, and is not affiliated with Unity Technologies.

---

**License:** MIT — see [LICENSE](LICENSE).
