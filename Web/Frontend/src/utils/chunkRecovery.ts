const chunkReloadKey = 'colorvision-web-chunk-reload-at'
const reloadCooldownMs = 60_000

/** Recover once when an open tab references chunks removed by a new deploy. */
export function installChunkRecovery() {
  window.addEventListener('vite:preloadError', () => {
    // Let Vite reject the import so the error boundary receives the original error.
    const now = Date.now()
    try {
      const previous = Number(window.sessionStorage.getItem(chunkReloadKey) || 0)
      if (Number.isFinite(previous) && now - previous < reloadCooldownMs) return
      window.sessionStorage.setItem(chunkReloadKey, String(now))
    } catch {
      // Without storage the reload limit cannot survive a page reload.
      return
    }
    window.location.reload()
  })
}
