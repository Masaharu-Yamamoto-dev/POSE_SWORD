import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.jsx'
import { guardTextInputKeys } from './keyboardGuard.js'
import { loadImage } from './preloadAssets.js'

// 入力欄のキー操作（文字を消す等）を、裏で動いている Unity に止めさせない（Unity より先に登録する）
guardTextInputKeys()

// 最初の画面（タイトル）は、ロゴと文字（黒バラフォントの絞った版）が読み込めてから出す。
// 先に画面を出すと、ロゴや文字が少し遅れて現れるため。回線が遅いときに待たせすぎないよう、上限を決めておく
// （ロゴは index.html の preload で、この JS より先に取りに行っている）
const FIRST_SCREEN_WAIT_MS = 3000
const firstScreenReady = Promise.race([
  Promise.all([loadImage('/logo.png'), document.fonts?.load('1em KurobaraUI').catch(() => {})]),
  new Promise(resolve => setTimeout(resolve, FIRST_SCREEN_WAIT_MS)),
])

firstScreenReady.then(() => {
  createRoot(document.getElementById('root')).render(
    <StrictMode>
      <App />
    </StrictMode>,
  )
})
