<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../images/logo-header-dark.png">
    <img alt="MCP for Unity" src="../images/logo-header-light.png" width="400">
  </picture>
</p>

<div align="center">

[简体中文](../../README.md) <img src="../images/connector.svg" alt="↔" height="14"> [English](README-en.md) &nbsp;&nbsp;&nbsp;|&nbsp;&nbsp;&nbsp; [VPM Listing](https://alisacat-s.github.io/unity-mcp/) <img src="../images/connector.svg" alt="↔" height="14"> [Discord](https://discord.gg/y4p8KfzrN4) <img src="../images/connector.svg" alt="↔" height="14"> [Wiki](https://coplaydev.github.io/unity-mcp/)

</div>

## Fork Changes

Based on upstream [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp) **`v10.4.1`**, with the following additions and optimizations:

<p align="center">
  <img alt="Unity main toolbar MCP status bar" src="../images/toolbar-status-bar.png">
</p>

- **Unity Main Toolbar Status Bar**: Shows live server & session status on the right side of the Unity toolbar with one-click Start / Stop / Connect, a quick-action dropdown, hover startup-timing breakdown, and automatic Chinese / English UI support.
- **Auto-Start with Project**: Dropdown submenu (`Off / This Project / Global`) that waits for Editor initialization and compilation to settle before launching and connecting automatically.
- **Faster Local Startup**: Persistent per-version Python runtime with precompiled bytecode (retaining up to 6 cached versions) to bypass `uvx` resolution and network checks on repeat launches; strips unused dependencies and blocking startup checks while caching path and offline probes.
- **VPM (ALCOM / VCC) Distribution & CI**: Publishes VPM package `com.alisacat.unity-mcp-vrc` via `https://alisacat-s.github.io/unity-mcp/index.json` with automated Unity package and version-matched Python wheel releases.
- **Read-Only Update Notifications**: Periodically checks the VPM listing in the background, highlighting the status bar in light yellow when an update is available and directing you to VCC / ALCOM without modifying project files inside Unity.
- **Non-Blocking Editor UX**: Lazy-loaded window tabs, deferred foldout config generation, and async server / environment checks to keep the Unity main thread responsive.

---

## Quickstart

**Requirements:** Unity **2021.3 LTS → 6.x** · Python **3.10+** (via [`uv`](https://docs.astral.sh/uv/)). Works with **any MCP client** — Claude, Codex, Cursor, VS Code, Windsurf, Cline, Gemini CLI, and more.

1. **Install**
   - **VPM (ALCOM / VCC — Recommended for VRChat projects):** Add repository `https://alisacat-s.github.io/unity-mcp/index.json` (or open the [VPM listing page](https://alisacat-s.github.io/unity-mcp/)) and install **MCP for Unity (VRC)** (`com.alisacat.unity-mcp-vrc`).
   - **Unity Package Manager (Git URL):** `https://github.com/AlisaCat-S/unity-mcp.git?path=/MCPForUnity#main` &nbsp;_(upstream: `https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main`, replace `#main` with `#v10.4.1` to pin a release, or use `openupm add com.coplaydev.unity-mcp`)_
2. **Start & Configure** — Click **Start** on the Unity toolbar status bar, and run `Window → MCP for Unity → Configure All Detected Clients`.
3. **Prompt** — *"Create a cube at the origin and add a Rigidbody."* The cube appears in seconds.

---

## What it does

MCP for Unity bridges AI assistants with the Unity Editor via [Model Context Protocol](https://modelcontextprotocol.io/introduction) — manage assets, edit scenes & C# scripts, run tests, profile, and build. 50 focused MCP tool entrypoints, any client, free & MIT.

**[Browse the full tool catalog →](https://coplaydev.github.io/unity-mcp/reference/tools)**

<p align="center">
  <img alt="MCP for Unity building a scene" src="../images/building_scene.gif">
</p>

<details>
<summary><strong>Recent Upstream Updates</strong></summary>

* **[v10.4.1](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.1)** (2026-12-30)
* **[v10.4.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.4.0)** (2026-12-27)
* **[v10.3.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.3.0)** (2026-10-04)
* **[v10.2.0](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.2.0)** (2026-09-01)
* **[v10.1.2](https://github.com/CoplayDev/unity-mcp/releases/tag/v10.1.2)** (2026-08-02)

Full history: [Release Notes](https://coplaydev.github.io/unity-mcp/releases).

</details>

---

## Advanced

- **Multiple Unity instances** — [Multi-Instance Routing](https://coplaydev.github.io/unity-mcp/guides/multi-instance)
- **Tool groups (vfx / animation / ui / testing / etc.)** — [Tool Groups](https://coplaydev.github.io/unity-mcp/guides/tool-groups)
- **v10 asset generation and upgrade notes** — [v10 Migration](https://coplaydev.github.io/unity-mcp/migrations/v10)
- **Roslyn script validation** — [Roslyn Validation](https://coplaydev.github.io/unity-mcp/guides/roslyn)
- **Remote-hosted server with auth** — [Remote Server Auth](https://coplaydev.github.io/unity-mcp/guides/remote-server-auth)

## Community & Contributing

- [Discord](https://discord.gg/y4p8KfzrN4) · [Issues](https://github.com/CoplayDev/unity-mcp/issues) · [Discussions](https://github.com/CoplayDev/unity-mcp/discussions)
- Security: [SECURITY.md](../../SECURITY.md) · Contributing: [CONTRIBUTING.md](../../CONTRIBUTING.md) and [Dev Setup](https://coplaydev.github.io/unity-mcp/contributing/dev-setup).

## Star History

[![Star History Chart](https://star-history.dera.page/svg?repos=CoplayDev/unity-mcp&type=Date)](https://star-history.dera.page/#CoplayDev/unity-mcp&Date)

## Citation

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

## Upstream & Disclaimer

Upstream is sponsored and maintained by [Aura](https://www.tryaura.dev/) (see also [Autopilot](https://github.com/ramenvr/autopilot) for open-source automated playtesting). This project is a free and open-source tool for the Unity Editor, and is not affiliated with Unity Technologies.

---

**License:** MIT — see [LICENSE](../../LICENSE).
