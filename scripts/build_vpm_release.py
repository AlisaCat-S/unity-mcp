#!/usr/bin/env python3
"""Build VPM package (.zip), matching Python server wheel (.whl), and VPM listing (index.json)."""

from __future__ import annotations

import argparse
import hashlib
import html
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.parse
import zipfile
from pathlib import Path
from typing import Any

SEMVER_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$")
STRICT_RELEASE_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")


def load_json(path: Path) -> dict[str, Any]:
    with path.open("r", encoding="utf-8") as f:
        return json.load(f)


def write_json(path: Path, data: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, indent=2, ensure_ascii=False)
        f.write("\n")


def parse_semver_base(version: str) -> tuple[int, int, int]:
    match = SEMVER_RE.match(version.strip())
    if not match:
        raise ValueError(f"Invalid SemVer version string: {version!r}")
    return int(match.group(1)), int(match.group(2)), int(match.group(3))


def semver_sort_key(version: str) -> tuple[int, int, int, int, str]:
    match = SEMVER_RE.match(version.strip())
    if not match:
        return (0, 0, 0, 0, version)
    major, minor, patch = int(match.group(1)), int(match.group(2)), int(match.group(3))
    is_stable = 1 if STRICT_RELEASE_RE.match(version.strip()) else 0
    return (major, minor, patch, is_stable, version)


def get_existing_vpm_tags(repo_root: Path, tag_prefix: str) -> list[str]:
    result = subprocess.run(
        ["git", "tag", "-l", f"{tag_prefix}*"],
        cwd=str(repo_root),
        text=True,
        capture_output=True,
        check=False,
    )
    if result.returncode != 0:
        return []
    return [line.strip() for line in result.stdout.splitlines() if line.strip()]


def get_tags_on_head(repo_root: Path, tag_prefix: str) -> list[str]:
    result = subprocess.run(
        ["git", "tag", "--points-at", "HEAD", "-l", f"{tag_prefix}*"],
        cwd=str(repo_root),
        text=True,
        capture_output=True,
        check=False,
    )
    if result.returncode != 0:
        return []
    return [line.strip() for line in result.stdout.splitlines() if line.strip()]


def compute_next_version(
    upstream_version: str,
    existing_tags: list[str],
    tag_prefix: str,
    override_version: str | None = None,
) -> str:
    if override_version:
        override_version = override_version.strip().lstrip("v")
        if not SEMVER_RE.match(override_version):
            raise ValueError(f"Invalid override version: {override_version!r}")
        return override_version

    up_major, up_minor, up_patch = parse_semver_base(upstream_version)
    same_series_patches: list[int] = []
    for tag in existing_tags:
        if not tag.startswith(tag_prefix):
            continue
        ver_str = tag[len(tag_prefix):]
        match = STRICT_RELEASE_RE.match(ver_str)
        if not match:
            continue
        maj, min_, pat = int(match.group(1)), int(match.group(2)), int(match.group(3))
        if maj == up_major and min_ == up_minor:
            same_series_patches.append(pat)

    if not same_series_patches:
        return f"{up_major}.{up_minor}.{up_patch}"

    next_patch = max(max(same_series_patches) + 1, up_patch)
    return f"{up_major}.{up_minor}.{next_patch}"


def patch_pyproject_version(pyproject_path: Path, new_version: str) -> None:
    content = pyproject_path.read_text(encoding="utf-8")
    lines = content.splitlines(keepends=True)
    in_project = False
    replaced = False

    for idx, line in enumerate(lines):
        stripped = line.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            in_project = stripped == "[project]"
            continue
        if in_project and re.match(r'^version\s*=\s*"[^"]*"', stripped):
            newline = "\r\n" if line.endswith("\r\n") else "\n"
            lines[idx] = f'version = "{new_version}"{newline}'
            replaced = True
            break

    if not replaced:
        raise RuntimeError(f"Could not locate [project].version in {pyproject_path}")

    pyproject_path.write_text("".join(lines), encoding="utf-8")


def build_python_wheel(server_src_dir: Path, stage_server_dir: Path, dist_dir: Path, version: str) -> Path:
    if stage_server_dir.exists():
        shutil.rmtree(stage_server_dir)
    dist_dir.mkdir(parents=True, exist_ok=True)

    shutil.copytree(
        server_src_dir,
        stage_server_dir,
        ignore=shutil.ignore_patterns(
            "__pycache__",
            "*.pyc",
            "*.pyo",
            ".venv",
            "build",
            "dist",
            "*.egg-info",
            ".pytest_cache",
            "htmlcov",
            ".coverage",
        ),
    )

    patch_pyproject_version(stage_server_dir / "pyproject.toml", version)

    wheel_out_dir = stage_server_dir / "_wheel_out"
    wheel_out_dir.mkdir(parents=True, exist_ok=True)

    uv_bin = shutil.which("uv")
    if uv_bin:
        cmd = [uv_bin, "build", "--wheel", "--out-dir", str(wheel_out_dir), str(stage_server_dir)]
    else:
        cmd = [sys.executable, "-m", "build", "--wheel", "--outdir", str(wheel_out_dir), str(stage_server_dir)]

    subprocess.run(cmd, check=True)

    wheels = sorted(wheel_out_dir.glob("*.whl"))
    if len(wheels) != 1:
        raise RuntimeError(f"Expected 1 wheel artifact, found {len(wheels)}: {wheels}")

    dest_wheel = dist_dir / wheels[0].name
    shutil.copy2(wheels[0], dest_wheel)
    return dest_wheel


def create_vpm_zip(package_dir: Path, zip_path: Path) -> str:
    """Create a VPM-compliant zip with package.json at root, preserving all .meta files."""
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()

    files = sorted(
        p for p in package_dir.rglob("*")
        if p.is_file() and ".git" not in p.parts and p.name not in {".DS_Store", "Thumbs.db"}
    )
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for file_path in files:
            rel = file_path.relative_to(package_dir).as_posix()
            zi = zipfile.ZipInfo(filename=rel, date_time=(2020, 1, 1, 0, 0, 0))
            zi.compress_type = zipfile.ZIP_DEFLATED
            zf.writestr(zi, file_path.read_bytes())

    sha256 = hashlib.sha256()
    with zip_path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            sha256.update(chunk)
    return sha256.hexdigest().lower()


def write_github_outputs(path_str: str | None, values: dict[str, str]) -> None:
    target = path_str or os.environ.get("GITHUB_OUTPUT")
    if not target:
        return
    with Path(target).open("a", encoding="utf-8") as f:
        for key, value in values.items():
            f.write(f"{key}={value}\n")


def cmd_build(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve()
    config = load_json(repo_root / args.config)

    tag_prefix = config.get("tagPrefix", "vpm-v")
    package_name = config["packageName"]
    display_name = config["displayName"]
    repo_author = config["repoAuthor"]
    gh_repo = args.github_repo.strip("/")

    head_tags = get_tags_on_head(repo_root, tag_prefix)
    if head_tags and not args.force and not args.override_version:
        print(f"HEAD already tagged with VPM release(s): {', '.join(head_tags)}; skipping build.")
        write_github_outputs(args.github_output, {"skipped": "true"})
        return 0

    src_pkg_dir = repo_root / "MCPForUnity"
    src_server_dir = repo_root / "Server"
    upstream_manifest = load_json(src_pkg_dir / "package.json")
    upstream_version = upstream_manifest["version"]

    existing_tags = get_existing_vpm_tags(repo_root, tag_prefix)
    if args.extra_existing_tags:
        existing_tags.extend(t.strip() for t in args.extra_existing_tags.split(",") if t.strip())

    version = compute_next_version(
        upstream_version=upstream_version,
        existing_tags=existing_tags,
        tag_prefix=tag_prefix,
        override_version=args.override_version,
    )
    tag = f"{tag_prefix}{version}"

    work_dir = Path(args.work_dir).resolve()
    dist_dir = Path(args.dist_dir).resolve()
    if work_dir.exists():
        shutil.rmtree(work_dir)
    dist_dir.mkdir(parents=True, exist_ok=True)

    # 1. Build matching Python server wheel
    wheel_path = build_python_wheel(
        server_src_dir=src_server_dir,
        stage_server_dir=work_dir / "server",
        dist_dir=dist_dir,
        version=version,
    )
    wheel_url = f"https://github.com/{gh_repo}/releases/download/{tag}/{wheel_path.name}"

    # 2. Stage Unity package and transform package.json (without modifying tracked git files)
    stage_pkg_dir = work_dir / "package"
    shutil.copytree(
        src_pkg_dir,
        stage_pkg_dir,
        ignore=shutil.ignore_patterns(".git", ".DS_Store", "Thumbs.db"),
    )

    gh_owner, _, gh_repo_name = gh_repo.partition("/")
    default_listing_url = (
        f"https://{gh_owner.lower()}.github.io/{gh_repo_name}/index.json"
        if gh_owner and gh_repo_name
        else ""
    )
    listing_url = config.get("vpmListingUrl") or default_listing_url

    pkg_manifest = dict(upstream_manifest)
    pkg_manifest["name"] = package_name
    pkg_manifest["version"] = version
    pkg_manifest["displayName"] = display_name
    pkg_manifest["documentationUrl"] = f"https://github.com/{gh_repo}"
    pkg_manifest["vpmDependencies"] = dict(config.get("vpmDependencies", {}))
    pkg_manifest["hideInEditor"] = bool(config.get("hideInEditor", False))
    pkg_manifest["mcpServerPackageSource"] = wheel_url
    if listing_url:
        pkg_manifest["vpmListingUrl"] = listing_url
    pkg_manifest["author"] = {
        "name": repo_author,
        "url": f"https://github.com/{gh_repo}",
    }
    write_json(stage_pkg_dir / "package.json", pkg_manifest)

    zip_filename = f"{package_name}-{version}.zip"
    zip_path = dist_dir / zip_filename
    zip_sha256 = create_vpm_zip(stage_pkg_dir, zip_path)

    zip_url = f"https://github.com/{gh_repo}/releases/download/{tag}/{zip_filename}"
    version_entry = dict(pkg_manifest)
    version_entry["url"] = zip_url
    version_entry["zipSHA256"] = zip_sha256
    version_entry["changelogUrl"] = f"https://github.com/{gh_repo}/releases/tag/{tag}"

    version_json_path = dist_dir / "vpm-version.json"
    write_json(version_json_path, version_entry)

    outputs = {
        "skipped": "false",
        "package_name": package_name,
        "version": version,
        "upstream_version": upstream_version,
        "tag": tag,
        "zip_path": str(zip_path),
        "zip_filename": zip_filename,
        "zip_sha256": zip_sha256,
        "wheel_path": str(wheel_path),
        "wheel_filename": wheel_path.name,
        "wheel_url": wheel_url,
        "version_json_path": str(version_json_path),
    }
    write_github_outputs(args.github_output, outputs)

    for k, v in outputs.items():
        print(f"{k:18s}: {v}")
    return 0


def render_index_html(
    repo_name: str,
    repo_author: str,
    repo_url: str,
    github_repo: str,
    packages: dict[str, Any],
) -> str:
    vcc_link = "vcc://vpm/addRepo?url=" + urllib.parse.quote(repo_url, safe="")
    rows: list[str] = []
    for pkg_id, pkg_data in sorted(packages.items()):
        versions = pkg_data.get("versions", {})
        sorted_vers = sorted(versions.keys(), key=semver_sort_key, reverse=True)
        latest = sorted_vers[0] if sorted_vers else "-"
        display = versions.get(latest, {}).get("displayName", pkg_id)
        rows.append(
            f"<tr>"
            f"<td>{html.escape(display)}</td>"
            f"<td><code>{html.escape(pkg_id)}</code></td>"
            f"<td>{html.escape(latest)}</td>"
            f"<td>{len(sorted_vers)}</td>"
            f"</tr>"
        )
    table_body = "\n".join(rows) if rows else '<tr><td colspan="4">暂无可用版本</td></tr>'

    return f"""<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{html.escape(repo_name)}</title>
  <style>
    :root {{ color-scheme: light dark; }}
    body {{
      font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
      max-width: 780px;
      margin: 48px auto;
      padding: 0 20px;
      line-height: 1.6;
    }}
    .actions {{ display: flex; flex-wrap: wrap; gap: 12px; margin: 20px 0; }}
    .btn {{
      display: inline-block;
      padding: 10px 18px;
      border-radius: 8px;
      background: #2563eb;
      color: #fff;
      text-decoration: none;
      font-weight: 600;
      border: none;
      cursor: pointer;
    }}
    .btn-secondary {{
      background: transparent;
      color: inherit;
      border: 1px solid currentColor;
    }}
    .url-box {{
      display: flex;
      gap: 8px;
      align-items: center;
      margin: 12px 0 28px;
    }}
    input.url {{
      flex: 1;
      padding: 8px 10px;
      border-radius: 6px;
      border: 1px solid #8886;
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 13px;
    }}
    table {{ width: 100%; border-collapse: collapse; margin-top: 12px; }}
    th, td {{ text-align: left; padding: 10px 8px; border-bottom: 1px solid #8884; }}
    footer {{ margin-top: 32px; font-size: 13px; opacity: 0.75; }}
  </style>
</head>
<body>
  <h1>{html.escape(repo_name)}</h1>
  <div class="actions">
    <a class="btn" href="{html.escape(vcc_link)}">添加到 ALCOM / VCC</a>
    <a class="btn btn-secondary" href="https://github.com/{html.escape(github_repo)}">查看仓库</a>
  </div>
  <div class="url-box">
    <input class="url" id="repo-url" type="text" readonly value="{html.escape(repo_url)}" />
    <button class="btn btn-secondary" type="button" onclick="copyUrl()">复制地址</button>
  </div>
  <table>
    <thead>
      <tr>
        <th>名称</th>
        <th>包标识</th>
        <th>最新版本</th>
        <th>版本数</th>
      </tr>
    </thead>
    <tbody>
      {table_body}
    </tbody>
  </table>
  <footer>维护者：{html.escape(repo_author)}</footer>
  <script>
    function copyUrl() {{
      const el = document.getElementById('repo-url');
      navigator.clipboard.writeText(el.value);
    }}
  </script>
</body>
</html>
"""


def cmd_index(args: argparse.Namespace) -> int:
    repo_root = Path(args.repo_root).resolve()
    config = load_json(repo_root / args.config)
    manifests_dir = Path(args.manifests_dir).resolve()
    site_dir = Path(args.site_dir).resolve()

    packages: dict[str, dict[str, dict[str, Any]]] = {}
    for manifest_file in sorted(manifests_dir.glob("*.json")):
        entry = load_json(manifest_file)
        pkg_name = entry.get("name")
        pkg_ver = entry.get("version")
        if not pkg_name or not pkg_ver:
            continue
        versions = packages.setdefault(pkg_name, {"versions": {}})["versions"]
        versions[pkg_ver] = entry

    # Sort versions newest-first for clean readability
    for pkg_data in packages.values():
        sorted_items = sorted(
            pkg_data["versions"].items(),
            key=lambda kv: semver_sort_key(kv[0]),
            reverse=True,
        )
        pkg_data["versions"] = dict(sorted_items)

    index_data = {
        "name": config["repoName"],
        "id": config["repoId"],
        "author": config["repoAuthor"],
        "url": args.repo_url,
        "packages": packages,
    }

    site_dir.mkdir(parents=True, exist_ok=True)
    write_json(site_dir / "index.json", index_data)
    (site_dir / "index.html").write_text(
        render_index_html(
            repo_name=config["repoName"],
            repo_author=config["repoAuthor"],
            repo_url=args.repo_url,
            github_repo=args.github_repo.strip("/"),
            packages=packages,
        ),
        encoding="utf-8",
        newline="\n",
    )

    total_versions = sum(len(p["versions"]) for p in packages.values())
    print(f"Generated {site_dir / 'index.json'} with {len(packages)} package(s), {total_versions} version(s).")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="VPM Fork Release & Listing Builder")
    sub = parser.add_subparsers(dest="command", required=True)

    p_build = sub.add_parser("build", help="Build VPM zip, Python wheel, and version manifest")
    p_build.add_argument("--repo-root", default=".")
    p_build.add_argument("--config", default="vpm-fork.json")
    p_build.add_argument("--github-repo", required=True, help="owner/repo")
    p_build.add_argument("--override-version", default=None)
    p_build.add_argument("--extra-existing-tags", default=None, help="Comma-separated additional tags")
    p_build.add_argument("--force", action="store_true")
    p_build.add_argument("--work-dir", default="build/vpm-work")
    p_build.add_argument("--dist-dir", default="dist/vpm")
    p_build.add_argument("--github-output", default=None)

    p_index = sub.add_parser("index", help="Assemble site/index.json and site/index.html from version manifests")
    p_index.add_argument("--repo-root", default=".")
    p_index.add_argument("--config", default="vpm-fork.json")
    p_index.add_argument("--github-repo", required=True, help="owner/repo")
    p_index.add_argument("--repo-url", required=True, help="Public URL to index.json")
    p_index.add_argument("--manifests-dir", required=True)
    p_index.add_argument("--site-dir", default="dist/site")

    args = parser.parse_args()
    if args.command == "build":
        return cmd_build(args)
    if args.command == "index":
        return cmd_index(args)
    return 1


if __name__ == "__main__":
    sys.exit(main())
