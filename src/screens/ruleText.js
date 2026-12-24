// ==========================================
// ルールの名前と説明（ロビーのルール設定・ルール説明、対戦開始の演出で同じ文を使う）
// ==========================================
// スタイルは gameMode（"0"＝剣・"1"＝独楽）、ルールは none＝一本勝負・lives＝オールスター・solo＝1 vs 3。
// 中の値は通信・Unity と同じものなので、ここでは画面に出す文字だけを決める。
// 説明は Unity の今の仕組みに合わせて書いている。数値や動きを変えたら、ここも合わせて直す。
import { HILT_DATABASE } from './hiltDatabase.js';

export const STYLE_NAME = { "0": "剣", "1": "独楽" };
export const STYLE_DESC = {
  "0": "剣を振り回して戦うモード",
  "1": "独楽のようにぶつかり合う半自動戦闘モード",
};

export const RULE_NAME = { none: "一本勝負", lives: "オールスター", solo: "1 vs 3" };
export const RULE_DESC = {
  none: "剣1本で戦い、最後まで残った人の勝ち！",
  lives: "手持ちの剣全てを使って戦うルール！",
  solo: "1人（ボス）対3人！（同士討ちなし）",
};
// スタイルごとに選べるルール（独楽には 1 vs 3 がない）
export const RULES_OF_STYLE = { "0": ["none", "lives", "solo"], "1": ["none", "lives"] };

// ---- ルール説明（スタイルごとのページ） ----
// controls：操作（keys は PC のキー）／basics：戦い方の決まり／rules：ルールごとの補足（無ければ RULE_DESC だけ）
// sp：SPのため方／skills：必殺技（icon・name・desc、who は誰の技か）
const SPECIAL_CONTROL = { name: "必殺技", text: "SPが溜まったら、必殺技ボタンを押して発動！", keys: "スペース・S キー" };
const SP_TEXT = "SPは時間経過か被ダメージで溜まるぞ！";
const HIT_TO_WIN = "剣をぶつけて相手のHPを0にすれば勝ち！";

export const STYLE_GUIDE = {
  "0": {
    controls: [
      { name: "移動", text: "画面の右半分を押すと右へ、左半分を押すと左へ回転しながら移動するぞ！", keys: "A・D キー" },
      SPECIAL_CONTROL,
    ],
    basics: [
      HIT_TO_WIN,
      "速くぶつかるほど、威力が上がる！",
      "尖った所で当てると会心、相手の柄に当てると弱点で、ダメージ増加！",
    ],
    rules: {
      solo: "ボスはHP・攻撃・大きさが強化されます。4人そろうと遊べます（ボスはNPCにもできます）",
    },
    sp: SP_TEXT,
    skillsNote: "必殺技は柄で決まります。柄は武器庫やロビー画面で付け替えられます",
    skills: [
      ...Object.values(HILT_DATABASE).map(h => ({ icon: h.skillIcon, name: h.skillName, desc: h.skillDescription, who: h.name })),
      { icon: "/skill-icons/grasp.png", name: "オレ掌握斬", desc: "近くの敵を行動不能にし、まとめて薙ぎ払う！", who: "1 vs 3 のボス（SP200）" },
    ],
  },
  "1": {
    controls: [
      { name: "突進", text: "画面を押すと、相手に向かって突進！突進時に、一瞬だけ威力上昇と被ダメージ軽減の効果を得る！回転速度が一定以上ないと使えないぞ！", keys: "A・D キー" },
      SPECIAL_CONTROL,
    ],
    basics: [
      "剣は勝手に回転、移動する！",
      HIT_TO_WIN,
    ],
    rules: {},
    sp: SP_TEXT,
    skillsNote: "独楽では、全員の必殺技が竜巻猛突になります。SPは剣のスタイルより早くたまります",
    skills: [
      { icon: "/skill-icons/tornado.png", name: "竜巻猛突", desc: "竜巻のように回りながら突進する、必殺の一撃！", who: "全員" },
    ],
  },
};
