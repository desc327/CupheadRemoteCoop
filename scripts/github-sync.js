#!/usr/bin/env node
/**
 * CupheadRemoteCoop GitHub Publisher & Release Sync Script
 * Reads GitHub credentials dynamically from Windows Git Credential Manager (never stores secrets on disk).
 * Run with: node --use-system-ca scripts/github-sync.js [--init-repo] [--release v1.2.1] [--notes-file ...]
 */

const { execSync } = require('child_process');
const fs = require('fs');
const path = require('path');
const https = require('https');

const PROJECT_ROOT = path.resolve(__dirname, '..');
const REPO_NAME = 'CupheadRemoteCoop';
const REPO_DESC = '茶杯头 (Cuphead) 低延迟原生远程双人联机 Mod（BepInEx 5 + Harmony）：双端 0ms 本地操作手感、Steam P2P 好友直连 + IPv6/IPv4 双栈 UDP、全键盘/手柄联机菜单与主菜单入口、客机存档安全隔离。';
const REPO_TOPICS = ['cuphead', 'cuphead-mod', 'bepinex', 'multiplayer', 'coop', 'online-coop', 'unity-mod', 'harmony', 'steam-p2p'];

function getToken() {
  const attempts = [
    'protocol=https\nhost=github.com\nusername=x-access-token\n\n',
    'protocol=https\nhost=github.com\n\n'
  ];
  for (const inp of attempts) {
    try {
      const out = execSync('git credential-manager get', {
        input: inp,
        encoding: 'utf8',
        stdio: ['pipe', 'pipe', 'ignore'],
        env: { ...process.env, GCM_INTERACTIVE: 'never', GIT_TERMINAL_PROMPT: '0' }
      });
      for (const line of out.split(/\r?\n/)) {
        if (line.startsWith('password=')) {
          const t = line.slice(9).trim();
          if (t) return t;
        }
      }
    } catch {}
  }
  throw new Error('无法从 Git Credential Manager 读取 GitHub 凭据，请先登录 GitHub。');
}

function ghRequest(token, method, apiPath, bodyObj, customHeaders = {}, host = 'api.github.com') {
  return new Promise((resolve, reject) => {
    let payload = null;
    const headers = {
      'Authorization': 'Bearer ' + token,
      'User-Agent': 'CupheadRemoteCoop-Sync',
      'Accept': 'application/vnd.github+json',
      ...customHeaders
    };
    if (bodyObj !== undefined && bodyObj !== null) {
      if (Buffer.isBuffer(bodyObj)) {
        payload = bodyObj;
      } else {
        payload = Buffer.from(JSON.stringify(bodyObj), 'utf8');
        headers['Content-Type'] = 'application/json; charset=utf-8';
      }
      headers['Content-Length'] = payload.length;
    }

    const req = https.request({ hostname: host, path: apiPath, method, headers, timeout: 60000 }, res => {
      const chunks = [];
      res.on('data', c => chunks.push(c));
      res.on('end', () => {
        const text = Buffer.concat(chunks).toString('utf8');
        let json = null;
        try { json = text ? JSON.parse(text) : null; } catch {}
        resolve({ status: res.statusCode, json, text });
      });
    });
    req.on('error', reject);
    req.on('timeout', () => { req.destroy(new Error('GitHub API 请求超时')); });
    if (payload) req.write(payload);
    req.end();
  });
}

async function ensureRepo(token, owner) {
  const check = await ghRequest(token, 'GET', `/repos/${owner}/${REPO_NAME}`);
  if (check.status === 200) {
    console.log(`[GitHub] 仓库已存在: https://github.com/${owner}/${REPO_NAME}`);
    await ghRequest(token, 'PATCH', `/repos/${owner}/${REPO_NAME}`, {
      description: REPO_DESC,
      private: false,
      has_issues: true,
      has_wiki: false
    });
  } else if (check.status === 404) {
    console.log(`[GitHub] 正在创建公开仓库: ${owner}/${REPO_NAME} ...`);
    const created = await ghRequest(token, 'POST', '/user/repos', {
      name: REPO_NAME,
      description: REPO_DESC,
      private: false,
      auto_init: false,
      has_issues: true,
      has_wiki: false
    });
    if (created.status !== 201) {
      throw new Error(`创建仓库失败 (HTTP ${created.status}): ${created.text}`);
    }
    console.log(`[GitHub] 公开仓库创建成功: https://github.com/${owner}/${REPO_NAME}`);
  } else {
    throw new Error(`检查仓库失败 (HTTP ${check.status}): ${check.text}`);
  }

  // Update repository topics
  await ghRequest(token, 'PUT', `/repos/${owner}/${REPO_NAME}/topics`, { names: REPO_TOPICS });
  console.log('[GitHub] 仓库简介与 Topics 标签已同步更新');
}

function extractChangelogSection(versionTag) {
  const clPath = path.join(PROJECT_ROOT, 'CHANGELOG.md');
  if (!fs.existsSync(clPath)) return `Release ${versionTag}`;
  const content = fs.readFileSync(clPath, 'utf8');
  const escaped = versionTag.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(`## \\[${escaped}\\][^\\n]*\\n([\\s\\S]*?)(?=\\n## \\[|$)`);
  const m = content.match(re);
  if (m && m[1].trim()) {
    return m[1].trim();
  }
  return `CupheadRemoteCoop ${versionTag} 更新发布。`;
}

async function publishRelease(token, owner, tag, customNotes) {
  const body = (customNotes || extractChangelogSection(tag))
    + '\n\n---\n### 安装说明\n- **普通玩家（推荐）**：下载 `CupheadRemoteCoop-FriendPack.zip` 解压后双击 `一键安装到茶杯头.bat` 即可一键安装（含 BepInEx 5 与最新插件）。\n- **仅更新插件**：已有 BepInEx 5 的玩家可直接下载 `CupheadRemoteCoop.dll` 覆盖至 `Cuphead\\BepInEx\\plugins\\CupheadRemoteCoop\\`。';

  // Check if release already exists for tag
  let rel = null;
  const existing = await ghRequest(token, 'GET', `/repos/${owner}/${REPO_NAME}/releases/tags/${encodeURIComponent(tag)}`);
  if (existing.status === 200) {
    const upd = await ghRequest(token, 'PATCH', `/repos/${owner}/${REPO_NAME}/releases/${existing.json.id}`, {
      name: `CupheadRemoteCoop ${tag}`,
      body
    });
    rel = upd.json;
    console.log(`[Release] 已更新现有 Release: ${tag}`);
  } else {
    const created = await ghRequest(token, 'POST', `/repos/${owner}/${REPO_NAME}/releases`, {
      tag_name: tag,
      target_commitish: 'main',
      name: `CupheadRemoteCoop ${tag}`,
      body,
      draft: false,
      prerelease: false
    });
    if (created.status !== 201) {
      throw new Error(`创建 Release 失败 (HTTP ${created.status}): ${created.text}`);
    }
    rel = created.json;
    console.log(`[Release] 已发布新 Release: ${rel.html_url}`);
  }

  // Upload assets (replace if asset name already exists)
  const assetsToUpload = [
    {
      file: path.join(PROJECT_ROOT, 'dist', 'CupheadRemoteCoop-FriendPack.zip'),
      name: 'CupheadRemoteCoop-FriendPack.zip',
      mime: 'application/zip'
    },
    {
      file: path.join(PROJECT_ROOT, 'bin', 'Release', 'CupheadRemoteCoop.dll'),
      name: 'CupheadRemoteCoop.dll',
      mime: 'application/octet-stream'
    }
  ];

  const curAssets = (await ghRequest(token, 'GET', `/repos/${owner}/${REPO_NAME}/releases/${rel.id}/assets`)).json || [];
  for (const a of assetsToUpload) {
    if (!fs.existsSync(a.file)) continue;
    const dup = curAssets.find(x => x.name === a.name);
    if (dup) {
      await ghRequest(token, 'DELETE', `/repos/${owner}/${REPO_NAME}/releases/assets/${dup.id}`);
    }
    const buf = fs.readFileSync(a.file);
    const up = await ghRequest(
      token,
      'POST',
      `/repos/${owner}/${REPO_NAME}/releases/${rel.id}/assets?name=${encodeURIComponent(a.name)}`,
      buf,
      { 'Content-Type': a.mime },
      'uploads.github.com'
    );
    if (up.status !== 201) {
      throw new Error(`上传附件 ${a.name} 失败 (HTTP ${up.status}): ${up.text}`);
    }
    console.log(`[Release] 已上传附件: ${a.name} (${(buf.length / 1024).toFixed(1)} KB)`);
  }
}

async function main() {
  const args = process.argv.slice(2);
  const doInit = args.includes('--init-repo');
  const relIdx = args.indexOf('--release');
  const releaseTag = relIdx >= 0 ? args[relIdx + 1] : null;

  const token = getToken();
  const me = await ghRequest(token, 'GET', '/user');
  if (me.status !== 200 || !me.json || !me.json.login) {
    throw new Error(`GitHub 身份校验失败 (HTTP ${me.status})`);
  }
  const owner = me.json.login;
  console.log(`[GitHub] 已登录账号: ${owner}`);

  if (doInit) {
    await ensureRepo(token, owner);
  }

  if (releaseTag) {
    await publishRelease(token, owner, releaseTag, null);
  }
}

main().catch(err => {
  console.error('[Error]', err.message);
  process.exit(1);
});
