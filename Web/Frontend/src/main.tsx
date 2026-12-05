import '@ant-design/v5-patch-for-react-19'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.tsx'
import { installChunkRecovery } from './utils/chunkRecovery'

installChunkRecovery()

const root = document.getElementById('root')!

function renderApp() {
  createRoot(root).render(
    <StrictMode>
      <App />
    </StrictMode>,
  )
}

if (root.querySelector('[data-initial-home]')) {
  const showLoadError = () => {
    const status = root.querySelector('[data-initial-home-status]')
    if (status) status.textContent = '首页功能暂时无法加载，可继续使用上方入口。'
  }
  // Keep the links available while the homepage chunk loads or recovers.
  void import('./pages/HomePage').then((module: typeof import('./pages/HomePage') | undefined) => {
    if (module) renderApp()
    else showLoadError()
  }, showLoadError)
} else {
  renderApp()
}
