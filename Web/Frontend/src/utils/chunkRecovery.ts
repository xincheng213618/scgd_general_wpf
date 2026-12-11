const chunkReloadKey = 'colorvision-web-chunk-reload-at'
const reloadCooldownMs = 60_000
const locallyHandledFailures = new WeakSet<object>()

export function handleChunkFailureLocally(error: unknown) {
  if (error && typeof error === 'object') locallyHandledFailures.add(error)
}

function reloadOnce() {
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
}

/** Recover once when an open tab references chunks removed by a new deploy. */
export function installChunkRecovery() {
  window.addEventListener('vite:preloadError', (event) => {
    const error = (event as Event & { payload?: unknown }).payload
    if (!error || typeof error !== 'object') {
      reloadOnce()
      return
    }
    // Vite rejects after dispatching this event. Let the panel catch it first.
    setTimeout(() => {
      if (!locallyHandledFailures.has(error)) reloadOnce()
    }, 0)
  })
}
