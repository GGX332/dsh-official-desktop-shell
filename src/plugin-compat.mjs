#!/usr/bin/env node
/**
 * DSH 桌面壳 · 插件兼容性扫描器
 *
 * 回答三个问题：
 *   1) 官方内核最新版是多少、当前装的是什么
 *   2) 已安装插件（市场 npm / 本地 link·file / git·url 其他来源）在目标内核版本下有多少能直接加载
 *   3) 本地自制插件声明与新内核不符时，自动改写 engines.dsh 使其兼容（原件备份）
 *
 * 判定用内核同款 semver（profile 的 node_modules/semver，includePrerelease），
 * 与 DSH 加载插件时的引擎检查一致：0.2.2-rc.5 满足 ">=0.2.1-rc.2 <0.3.0-0"，0.3.0-rc.1 不满足。
 *
 * 用法：
 *   node plugin-compat.mjs scan  --profile <profileDir> [--target <version>] [--json]
 *   node plugin-compat.mjs adapt --profile <profileDir> --target <version> [--json]
 */

import fs from 'node:fs'
import path from 'node:path'
import { createRequire } from 'node:module'

const args = process.argv.slice(2)
const cmd = args[0] || 'scan'
function arg(name, dflt) {
  const i = args.indexOf('--' + name)
  if (i < 0) return dflt
  const v = args[i + 1]
  return v && !v.startsWith('--') ? v : true
}
const profileDir = String(arg('profile', process.env.DSH_PROFILE_DIR || ''))
const targetOverride = arg('target', null)
const asJson = args.includes('--json')

if (!profileDir || !fs.existsSync(path.join(profileDir, 'package.json'))) {
  console.log(JSON.stringify({ ok: false, error: 'profile dir invalid: ' + profileDir }))
  process.exit(2)
}

const require = createRequire(path.join(profileDir, 'package.json'))
let semver
try { semver = require('semver') } catch { semver = null }
if (!semver) {
  console.log(JSON.stringify({ ok: false, error: 'semver unavailable in profile' }))
  process.exit(3)
}

const PROFILE_PKG = path.join(profileDir, 'package.json')
const profilePkg = JSON.parse(fs.readFileSync(PROFILE_PKG, 'utf8'))
const deps = profilePkg.dependencies || {}
const bundles = (profilePkg.dsh && profilePkg.dsh.profile && profilePkg.dsh.profile.bundles) || []

const REGISTRIES = ['https://registry.npmmirror.com', 'https://registry.npmjs.org']
const isOfficialCore = (n) => n === '@deepseek-ai/dsh' || n.startsWith('@deepseek-ai/dsh-')
const isBundle = (n) => bundles.includes(n)

function installedKernelVersion() {
  const cands = [
    path.join(path.dirname(process.execPath), 'node_modules', '@deepseek-ai', 'dsh', 'package.json'),
  ]
  for (const c of cands) {
    try { return JSON.parse(fs.readFileSync(c, 'utf8')).version } catch { /* 下一个 */ }
  }
  return null
}

async function registryLatest(pkg) {
  const enc = pkg.replace('/', '%2F')
  for (const base of REGISTRIES) {
    try {
      const ctrl = new AbortController()
      const t = setTimeout(() => ctrl.abort(), 9000)
      const res = await fetch(`${base}/${enc}/latest`, { signal: ctrl.signal, headers: { accept: 'application/json' } })
      clearTimeout(t)
      if (!res.ok) continue
      const m = await res.json()
      if (m && m.version) {
        return {
          version: m.version,
          range: (m.engines && typeof m.engines.dsh === 'string' && m.engines.dsh) ||
                 (m.peerDependencies && m.peerDependencies.dsh) || null,
          registry: base,
        }
      }
    } catch { /* 换源 */ }
  }
  return null
}

function localPathOf(spec) {
  if (!spec || typeof spec !== 'string') return null
  if (spec.startsWith('link:')) return spec.slice(5)
  if (spec.startsWith('file:')) return path.resolve(profileDir, spec.slice(5))
  return null
}

function sourceOf(name, spec) {
  if (localPathOf(spec)) return 'local'
  if (/^https?:|^git\+|^github:|^gitlab:|^bitbucket:/.test(String(spec || ''))) return 'other'
  return 'market'
}

function manifestAt(dir) {
  const p = path.join(dir, 'package.json')
  if (!fs.existsSync(p)) return null
  try { return { path: p, json: JSON.parse(fs.readFileSync(p, 'utf8')) } } catch { return null }
}

function rangeOf(manifest) {
  const j = manifest && manifest.json
  if (!j) return null
  if (j.engines && typeof j.engines.dsh === 'string') return j.engines.dsh
  if (j.peerDependencies && typeof j.peerDependencies.dsh === 'string') return j.peerDependencies.dsh
  return null
}

function satisfies(version, range) {
  if (!range) return null
  try { return semver.satisfies(version, range, { includePrerelease: true }) } catch { return null }
}

/** 本地插件 engines 适配：保留原有下界，把上界抬到目标内核的下一大版本 */
function adaptRange(oldRange, target) {
  const t = semver.parse(target) || semver.coerce(target)
  const nextMajor = `${(t ? t.major : 0) + 1}.0.0-0`
  const lower = String(oldRange || '')
    .split('||').map((s) => s.trim())
    .flatMap((s) => s.split(/\s+/))
    .find((p) => /^(>=|>|=)/.test(p)) || '>=0.0.0-0'
  return `${lower} <${nextMajor}`
}

async function scan(target) {
  const names = Object.keys(deps)
  for (const b of bundles) if (!names.includes(b)) names.push(b)

  const items = []
  for (const name of names) {
    const spec = deps[name]
    const isB = isBundle(name)
    const localDir = localPathOf(spec)
    const source = sourceOf(name, spec)

    // 官方内核 bundle：随内核版本发布，天然匹配
    if (isOfficialCore(name) && !localDir) {
      items.push({ name, site: 'builtin', spec: spec ? String(spec) : null, source: 'core', isBundle: isB, status: 'builtin', note: '随内核发布，升级自动匹配' })
      continue
    }

    const instDir = localDir || path.join(profileDir, 'node_modules', name)
    const manifest = manifestAt(instDir)
    const range = rangeOf(manifest)
    const version = (manifest && manifest.json.version) || null
    let status, note = ''

    if (!manifest) {
      status = 'missing'
      note = '安装目录或 package.json 缺失'
    } else if (!range) {
      status = 'unknown'
      note = '未声明 engines.dsh，内核放行'
    } else {
      const ok = satisfies(target, range)
      if (ok === true) status = 'compatible'
      else if (ok === null) { status = 'unknown'; note = 'engines.dsh 无法解析：' + range }
      else status = 'incompatible'
    }

    let latest = null
    if (status === 'incompatible' && source === 'market') {
      const m = await registryLatest(name)
      if (m) {
        latest = m.version
        const ok = satisfies(target, m.range)
        if (ok === true) {
          status = 'upgradable'
          note = `市场最新 ${m.version} 已支持目标内核，可升级解决`
        } else {
          note = `市场最新 ${m.version} 仍要求 engines.dsh=${m.range || '未声明'}，需作者适配`
        }
      } else {
        note = '查询市场最新版本失败，按不兼容处理'
      }
    }

    let fix = null
    if (status === 'incompatible' && source === 'local') {
      const to = adaptRange(range, target)
      fix = { name, path: manifest.path, from: range, to }
      note = (note ? note + '；' : '') + '本地插件，自动适配为 ' + to
    }

    items.push({
      name, version, site: source, spec: spec ? String(spec) : null, source, isBundle: isB,
      range, status, note: note || undefined, latest: latest || undefined, fix,
    })
  }

  const count = (s) => items.filter((i) => i.status === s).length
  const summary = {
    total: items.length,
    builtin: count('builtin'),
    compatible: count('compatible'),
    upgradable: count('upgradable'),
    incompatible: count('incompatible'),
    unknown: count('unknown'),
    missing: count('missing'),
    localFixable: items.filter((i) => i.fix).length,
    marketInstalled: items.filter((i) => i.status !== 'builtin' && i.source === 'market').length,
    localInstalled: items.filter((i) => i.status !== 'builtin' && i.source === 'local').length,
    otherInstalled: items.filter((i) => i.status !== 'builtin' && i.source === 'other').length,
  }
  return { ok: true, target, profile: profileDir, items, summary }
}

function applyFix(item) {
  const p = item.fix.path
  const raw = fs.readFileSync(p, 'utf8')
  const json = JSON.parse(raw)
  const stamp = new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19)
  const bak = p + '.compat-bak-' + stamp
  fs.copyFileSync(p, bak)
  json.engines = json.engines || {}
  json.engines.dsh = item.fix.to
  fs.writeFileSync(p, JSON.stringify(json, null, 2) + '\n', 'utf8')
  return { name: item.name, path: p, from: item.fix.from, to: item.fix.to, backup: bak, ok: true }
}

const SUMMARY_ZH = (s) =>
  `兼容 ${s.compatible} · 升级后可兼容 ${s.upgradable} · 不兼容 ${s.incompatible} · 未声明 ${s.unknown} · ` +
  `本地可自动适配 ${s.localFixable}（市场 ${s.marketInstalled} / 本地 ${s.localInstalled} / 其他 ${s.otherInstalled}，内置 ${s.builtin}）`

async function main() {
  const installed = installedKernelVersion()
  const passed = targetOverride && targetOverride !== true ? String(targetOverride) : null
  const target = passed || installed
  if (!target) {
    console.log(JSON.stringify({ ok: false, error: 'target kernel version unknown' }))
    process.exit(4)
  }
  const report = await scan(target)
  report.installed = installed
  if (cmd === 'adapt') {
    const applied = []
    for (const it of report.items) if (it.fix) {
      try { const r = applyFix(it); applied.push(r); it.applied = r } catch (e) { it.fixError = String((e && e.message) || e) }
    }
    report.applied = applied
  }
  if (asJson) console.log(JSON.stringify(report, null, 2))
  else {
    console.log(`目标内核 ${report.target}（当前安装 ${report.installed || '未知'}）`)
    for (const it of report.items) {
      console.log(`  [${it.status}] ${it.name}@${it.version || '?'} (${it.source}) ${it.range || ''} ${it.note || ''}`)
    }
    console.log('汇总: ' + SUMMARY_ZH(report.summary))
  }
}

main().catch((e) => {
  console.log(JSON.stringify({ ok: false, error: String((e && e.stack) || e) }))
  process.exit(1)
})
