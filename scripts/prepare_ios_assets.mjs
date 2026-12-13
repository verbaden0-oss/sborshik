/**
 * Подготовка iOS Info.plist и непрозрачного AppIcon после `npx cap add ios` на macOS.
 */
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, readdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'

const root = process.cwd()
const plistPath = resolve(root, 'ios/App/App/Info.plist')
const appIconDir = resolve(root, 'ios/App/App/Assets.xcassets/AppIcon.appiconset')
const sourceIcon = resolve(root, 'public/icon-512.png')

if (!existsSync(plistPath)) {
  throw new Error(`Missing iOS Info.plist at ${plistPath}`)
}

function setPlistValue(key, type, value) {
  try {
    execFileSync('/usr/libexec/PlistBuddy', ['-c', `Set :${key} ${value}`, plistPath], { stdio: 'pipe' })
  } catch {
    execFileSync('/usr/libexec/PlistBuddy', ['-c', `Add :${key} ${type} ${value}`, plistPath], { stdio: 'inherit' })
  }
}

setPlistValue('CFBundleDisplayName', 'string', 'VPS Desk')
setPlistValue('CFBundleDevelopmentRegion', 'string', 'ru')
setPlistValue('NSFaceIDUsageDescription', 'string', 'Защита доступа к VPS-серверу и агенту OpenCode с помощью Face ID')
setPlistValue('ITSAppUsesNonExemptEncryption', 'bool', 'false')

execFileSync('plutil', ['-lint', plistPath], { stdio: 'inherit' })

if (existsSync(sourceIcon) && existsSync(appIconDir)) {
  mkdirSync(appIconDir, { recursive: true })
  const flatBmp = join(tmpdir(), 'vpsdesk-appicon-flat.bmp')
  execFileSync('sips', ['-s', 'format', 'bmp', sourceIcon, '--out', flatBmp], { stdio: 'inherit' })

  const contentsPath = join(appIconDir, 'Contents.json')
  const targets = new Map()
  if (existsSync(contentsPath)) {
    const contents = JSON.parse(readFileSync(contentsPath, 'utf8'))
    for (const img of contents.images ?? []) {
      if (!img.filename) continue
      const base = Number.parseFloat(String(img.size ?? '1024').split('x')[0])
      const scale = Number.parseFloat(String(img.scale ?? '1x').replace('x', '')) || 1
      const px = Math.max(20, Math.round(base * scale))
      targets.set(img.filename, px)
    }
  }
  if (targets.size === 0) {
    for (const file of readdirSync(appIconDir)) {
      if (file.endsWith('.png')) targets.set(file, 1024)
    }
  }
  if (targets.size === 0) {
    targets.set('AppIcon-512@2x.png', 1024)
  }

  for (const [filename, px] of targets) {
    execFileSync(
      'sips',
      ['-s', 'format', 'png', '-z', String(px), String(px), flatBmp, '--out', join(appIconDir, filename)],
      { stdio: 'inherit' },
    )
  }
}

console.log('iOS Info.plist and AppIcon prepared for VPS Desk.')
