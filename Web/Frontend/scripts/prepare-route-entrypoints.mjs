import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

const routeEntries = {
  home: 'src/pages/HomePage.tsx',
  plugins: 'src/pages/PluginsPage.tsx',
  releases: 'src/pages/ReleasesPage.tsx',
  tools: 'src/pages/ToolsPage.tsx',
  updates: 'src/pages/UpdatesPage.tsx',
}

const homeInitialMarkup = `<div id="root">
    <main class="home-initial" data-initial-home>
      <section class="home-hero" aria-labelledby="home-initial-title">
        <img class="home-hero-icon" src="/brand/colorvision-icon.png" width="64" height="64" alt="">
        <h1 id="home-initial-title">ColorVision</h1>
        <p class="home-hero-description">工业视觉检测平台</p>
        <div class="home-download-actions">
          <a class="home-download-link" href="/releases">查看下载</a>
          <a class="home-download-link home-initial-secondary" href="/plugins">插件市场</a>
        </div>
        <div class="home-download-status" data-initial-home-status role="status"></div>
      </section>
    </main>
  </div>`

function collectAssets(manifest, root) {
  const visited = new Set()
  const scripts = new Set()
  const styles = new Set()

  function visit(key) {
    if (visited.has(key)) return
    const entry = manifest[key]
    if (!entry) throw new Error(`Bundle manifest is missing ${key}`)
    visited.add(key)
    scripts.add(entry.file)
    for (const file of entry.css ?? []) styles.add(file)
    for (const dependency of entry.imports ?? []) visit(dependency)
  }

  visit(root)
  return { scripts, styles }
}

export function prepareRouteEntrypoints(dist) {
  const manifestPath = join(dist, '.vite', 'manifest.json')
  if (!existsSync(manifestPath)) return

  const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'))
  const index = readFileSync(join(dist, 'index.html'), 'utf8')
  const rootMarkup = '<div id="root"></div>'
  const headEnd = index.indexOf('</head>')
  if (!index.includes(rootMarkup) || headEnd === -1) {
    throw new Error('Cannot generate route entries without the Vite app root and HTML head')
  }

  const shared = collectAssets(manifest, 'index.html')
  const entryDirectory = join(dist, 'route-entries')
  mkdirSync(entryDirectory, { recursive: true })

  for (const [name, entry] of Object.entries(routeEntries)) {
    const { scripts, styles } = collectAssets(manifest, entry)
    const isHome = name === 'home'
    const tags = [
      ...[...scripts].filter((file) => !shared.scripts.has(file))
        .map((file) => `<link rel="modulepreload" crossorigin href="/${file}">`),
      ...[...styles].filter((file) => !shared.styles.has(file))
        .map((file) => isHome
          ? `<link rel="stylesheet" crossorigin href="/${file}">`
          : `<link rel="preload" as="style" crossorigin href="/${file}">`),
    ]
    const head = `${index.slice(0, headEnd).trimEnd()}\n${tags.map((tag) => `    ${tag}\n`).join('')}`
    const document = `${head}  ${index.slice(headEnd)}`
    const html = isHome ? document.replace(rootMarkup, homeInitialMarkup) : document
    writeFileSync(join(entryDirectory, `${name}.html`), html)
  }
}
