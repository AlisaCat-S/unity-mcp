"""Tests for server startup optimizations and VPM listing metadata."""

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest

from core.config import config


def test_fastmcp_banner_and_update_check_disabled_by_default():
    """Importing main.py in a clean interpreter configures FastMCP settings before fastmcp initializes."""
    server_src = Path(__file__).resolve().parents[1] / "src"
    clean_env = {
        k: v
        for k, v in os.environ.items()
        if k
        not in (
            "FASTMCP_SHOW_SERVER_BANNER",
            "FASTMCP_CHECK_FOR_UPDATES",
            "FASTMCP_ENABLE_RICH_LOGGING",
        )
    }
    code = (
        f"import sys, json; sys.path.insert(0, {str(server_src)!r}); "
        "import main, fastmcp; "
        "print(json.dumps({"
        "'check_for_updates': getattr(fastmcp.settings, 'check_for_updates', None), "
        "'show_server_banner': getattr(fastmcp.settings, 'show_server_banner', None), "
        "'enable_rich_logging': getattr(fastmcp.settings, 'enable_rich_logging', None)"
        "}))"
    )
    proc = subprocess.run(
        [sys.executable, "-c", code],
        env=clean_env,
        capture_output=True,
        text=True,
        check=True,
    )
    payload = json.loads(proc.stdout.strip().splitlines()[-1])
    assert payload["check_for_updates"] == "off"
    assert payload["show_server_banner"] is False
    if payload["enable_rich_logging"] is not None:
        assert payload["enable_rich_logging"] is False


def test_pyproject_does_not_require_unused_fastapi():
    """Server/pyproject.toml should not pull in unused fastapi transitive dependencies."""
    pyproject_path = Path(__file__).resolve().parents[1] / "pyproject.toml"
    content = pyproject_path.read_text(encoding="utf-8")
    assert '"fastapi' not in content
    assert "'fastapi" not in content


@pytest.mark.asyncio
async def test_server_lifespan_http_mode_skips_legacy_tcp_discovery(monkeypatch):
    """HTTP transport mode uses WebSocket /hub/plugin and must skip legacy TCP port scanning on boot."""
    monkeypatch.delenv("UNITY_MCP_TELEMETRY_TIMEOUT", raising=False)
    import main as server_main

    monkeypatch.delenv("UNITY_MCP_SKIP_STARTUP_CONNECT", raising=False)
    monkeypatch.setattr(config, "transport_mode", "http")

    mock_pool = MagicMock()
    get_pool_mock = MagicMock(return_value=mock_pool)
    monkeypatch.setattr(server_main, "get_unity_connection_pool", get_pool_mock)
    monkeypatch.setattr(server_main, "_unity_connection_pool", None)
    monkeypatch.setattr(server_main, "_plugin_registry", None)
    monkeypatch.setattr(server_main.PluginHub, "configure", MagicMock())

    # Prevent deferred telemetry timers from running after the test finishes
    timer_mock = MagicMock()
    monkeypatch.setattr(server_main.threading, "Timer", MagicMock(return_value=timer_mock))

    dummy_mcp = MagicMock()
    async with server_main.server_lifespan(dummy_mcp) as ctx:
        assert ctx["pool"] is None
        get_pool_mock.assert_not_called()
        mock_pool.discover_all_instances.assert_not_called()


@pytest.mark.asyncio
async def test_server_lifespan_stdio_mode_discovers_legacy_instances(monkeypatch):
    """Stdio transport mode still discovers legacy TCP Unity instances on startup."""
    monkeypatch.delenv("UNITY_MCP_TELEMETRY_TIMEOUT", raising=False)
    import main as server_main

    monkeypatch.delenv("UNITY_MCP_SKIP_STARTUP_CONNECT", raising=False)
    monkeypatch.setattr(config, "transport_mode", "stdio")

    mock_pool = MagicMock()
    mock_pool.discover_all_instances.return_value = []
    get_pool_mock = MagicMock(return_value=mock_pool)
    monkeypatch.setattr(server_main, "get_unity_connection_pool", get_pool_mock)
    monkeypatch.setattr(server_main, "_unity_connection_pool", None)
    monkeypatch.setattr(server_main, "_plugin_registry", None)
    monkeypatch.setattr(server_main.PluginHub, "configure", MagicMock())

    timer_mock = MagicMock()
    monkeypatch.setattr(server_main.threading, "Timer", MagicMock(return_value=timer_mock))

    dummy_mcp = MagicMock()
    async with server_main.server_lifespan(dummy_mcp):
        get_pool_mock.assert_called_once()
        mock_pool.discover_all_instances.assert_called_once()


def test_build_vpm_release_includes_vpm_listing_url(tmp_path):
    """VPM release builder writes vpmListingUrl into the staged package.json."""
    script_path = Path(__file__).resolve().parents[2] / "scripts" / "build_vpm_release.py"
    assert script_path.exists()

    spec = importlib.util.spec_from_file_location("build_vpm_release", script_path)
    mod = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(mod)

    # Create a tiny fake repo layout to test cmd_build without building a full wheel
    repo_root = tmp_path / "repo"
    (repo_root / "MCPForUnity").mkdir(parents=True)
    (repo_root / "Server").mkdir(parents=True)
    (repo_root / "vpm-fork.json").write_text(
        json.dumps(
            {
                "repoName": "MCP for Unity (VRC)",
                "repoId": "com.alisacat.unity-mcp-vrc.vpm",
                "repoAuthor": "AlisaCat-S",
                "packageName": "com.alisacat.unity-mcp-vrc",
                "displayName": "MCP for Unity (VRC)",
                "tagPrefix": "vpm-v",
                "vpmDependencies": {},
                "hideInEditor": False,
            }
        ),
        encoding="utf-8",
    )
    (repo_root / "MCPForUnity" / "package.json").write_text(
        json.dumps({"name": "com.coplaydev.unity-mcp", "version": "10.4.0"}),
        encoding="utf-8",
    )

    fake_wheel = tmp_path / "dist" / "mcpforunityserver-10.4.1-py3-none-any.whl"
    fake_wheel.parent.mkdir(parents=True, exist_ok=True)
    fake_wheel.write_bytes(b"fake-wheel")

    args = MagicMock(
        repo_root=str(repo_root),
        config="vpm-fork.json",
        github_repo="AlisaCat-S/unity-mcp",
        override_version="10.4.1",
        extra_existing_tags=None,
        force=True,
        work_dir=str(tmp_path / "work"),
        dist_dir=str(tmp_path / "dist"),
        github_output=None,
    )

    with patch.object(mod, "build_python_wheel", return_value=fake_wheel), patch.object(
        mod, "get_tags_on_head", return_value=[]
    ), patch.object(mod, "get_existing_vpm_tags", return_value=[]):
        rc = mod.cmd_build(args)

    assert rc == 0
    version_manifest = json.loads((tmp_path / "dist" / "vpm-version.json").read_text(encoding="utf-8"))
    assert version_manifest["name"] == "com.alisacat.unity-mcp-vrc"
    assert version_manifest["vpmListingUrl"] == "https://alisacat-s.github.io/unity-mcp/index.json"
