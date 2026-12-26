// ==========================================
// 画像を使う前に読み込んでおく
// ==========================================
// 柄の画像と必殺技のアイコンは大きく、初めて出す画面で少し遅れて現れることがある。
// タイトルを出し終えたら先に読み込んでおき、ロビー・武器庫・錬成完了ではすぐに出せるようにする。
// 読み込んだ Image をここで持っておくと、同じ URL の <img> はブラウザが覚えている画像をそのまま使う。
import { HILT_DATABASE } from './screens/hiltDatabase.js';

// 一度読み込みを始めた画像（URL → 読み込みが済むと解決する Promise）。同じ画像を何度も取りに行かない
const loaded = new Map();
const kept = [];

// 画像を読み込み、表示できる形にするまで待つ（失敗しても待ち続けないよう、そのまま解決する）
export function loadImage(src) {
  if (!loaded.has(src)) {
    loaded.set(src, new Promise(resolve => {
      const img = new Image();
      kept.push(img);
      img.onload = () => (img.decode ? img.decode().catch(() => {}) : Promise.resolve()).then(resolve);
      img.onerror = () => resolve();
      img.src = src;
    }));
  }
  return loaded.get(src);
}

// ロビー・武器庫・錬成完了で使う画像：柄・必殺技のアイコン（独楽の竜巻猛突・1vs3 のボスの掌握斬も）・墨の筆跡
const UI_IMAGES = [
  ...Object.values(HILT_DATABASE).flatMap(h => [h.imageSrc, h.skillIcon]),
  '/skill-icons/tornado.png',
  '/skill-icons/grasp.png',
  '/sumi_touka.png',
];

export const preloadUiImages = () => UI_IMAGES.forEach(loadImage);
