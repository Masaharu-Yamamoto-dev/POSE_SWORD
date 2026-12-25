import { useState, useEffect, useLayoutEffect, useRef } from 'react';
import { PLAYER_COLORS, styles, swordImageSource } from '../styles';
import { MAX_PLAYERS, MIN_PLAYERS, SOLO_MODE_PLAYERS, bossStats } from '../network/HostRoom';
import { HILT_DATABASE } from './hiltDatabase.js';
import { RULES_OF_STYLE, RULE_DESC, RULE_NAME, STYLE_DESC, STYLE_GUIDE, STYLE_NAME } from './ruleText.js';
import InkButton from '../components/InkButton.jsx';
import { ConfirmSheet, EnsoInk } from '../components/SwordForgeParts.jsx';
import { STAT_LABELS, useAnimatedValues } from '../components/swordForge.js';
import './LobbyScreen.css';

// ==========================================
// 🌟 ステータス計算ヘルパー（柄補正適用・下限1設定）
// ==========================================
const getFinalStats = (sword) => {
  if (!sword) return { hp: 1, attack: 1, weight: 1 };
  const hilt = HILT_DATABASE[sword.hiltType || "0"] || HILT_DATABASE["0"];
  return {
    hp: Math.max(1, (sword.hp || 0) + (hilt.hpBonus || 0)),
    attack: Math.max(1, (sword.attack || 0) + (hilt.attackBonus || 0)),
    weight: Math.max(1, (sword.weight || 0) + (hilt.weightBonus || 0)),
  };
};

// 柄の補正を足す前の剣本体の値（独楽モード用）
const getBaseStats = (sword) => ({
  hp: Math.max(1, sword?.hp || 0),
  attack: Math.max(1, sword?.attack || 0),
  weight: Math.max(1, sword?.weight || 0),
});

// ほかの人の剣の本数（空きのスロットを除く）。古い送り方で一覧がないときは、装備中の1本だけ
const swordCountOf = swordData => swordData?.swords ? swordData.swords.filter(slot => slot && !slot.isEmpty).length : 1;
const hiltOf = sword => HILT_DATABASE[sword?.hiltType || "0"] || HILT_DATABASE["0"];
// 柄の並び順（武器庫の柄の選び方と同じ）。自分の必殺技アイコンを押すと、この順に次の柄へ替わる
const HILT_IDS = Object.keys(HILT_DATABASE);
const nextHiltOf = sword => HILT_IDS[(HILT_IDS.indexOf(sword?.hiltType || "0") + 1) % HILT_IDS.length];
const bladeOf = sword => sword?.imageSrc || swordImageSource(sword);

// 対戦で使う必殺技。剣モードは柄の必殺技、独楽は全員が竜巻猛突。1vs3 のボスは柄の必殺技に掌握斬が加わる
const TOP_SKILL = { skillName: "竜巻猛突", skillIcon: "/skill-icons/tornado.png" };
const BOSS_SKILL = { skillName: "オレ掌握斬", skillIcon: "/skill-icons/grasp.png" };
const skillsOf = (sword, gameMode, isBoss) =>
  gameMode === "1" ? [TOP_SKILL] : isBoss ? [hiltOf(sword), BOSS_SKILL] : [hiltOf(sword)];

// ==========================================
// レーダーチャート（HP・攻・重の三角形）と、右に並べる数字（武器庫と同じ形。柄の補正の内訳は出さない）
// ==========================================
// 上限は錬成で出る値の範囲（HP 100〜1000 / 攻・重 1〜100）。柄の補正で超えた分は外周で止める。
const RADAR_MAX = { hp: 1000, attack: 100, weight: 100 };
const RADAR_AXES = [[0, -1], [0.866, 0.5], [-0.866, 0.5]]; // 上：HP 右下：攻 左下：重

const RadarChart = ({ stats }) => {
  const cx = 59, cy = 56, radius = 34;
  const point = (i, scale) =>
    `${(cx + RADAR_AXES[i][0] * radius * scale).toFixed(1)},${(cy + RADAR_AXES[i][1] * radius * scale).toFixed(1)}`;
  const ring = scale => [0, 1, 2].map(i => point(i, scale)).join(' ');
  const values = [stats.hp / RADAR_MAX.hp, stats.attack / RADAR_MAX.attack, stats.weight / RADAR_MAX.weight]
    .map(v => Math.max(0.04, Math.min(1, v)));

  return (
    <svg className="lobby-radar" viewBox="0 0 118 100" role="img"
      aria-label={`HP ${Math.round(stats.hp)}、攻 ${Math.round(stats.attack)}、重 ${Math.round(stats.weight)}`}>
      <polygon className="lobby-radar__axis" points={ring(1)} />
      <polygon className="lobby-radar__axis" points={ring(0.5)} />
      {[0, 1, 2].map(i => {
        const [x, y] = point(i, 1).split(',');
        return <line key={i} className="lobby-radar__axis" x1={cx} y1={cy} x2={x} y2={y} />;
      })}
      <polygon className="lobby-radar__value" points={[0, 1, 2].map(i => point(i, values[i])).join(' ')} />
      <text x="59" y="13" textAnchor="middle">HP</text>
      <text x="99" y="89" textAnchor="middle">攻</text>
      <text x="19" y="89" textAnchor="middle">重</text>
    </svg>
  );
};

const StatsList = ({ values }) => (
  <div className="lobby-stats__list">
    {values.map((value, i) => (
      <div key={STAT_LABELS[i]} className="lobby-stats__row">
        <span className="lobby-stats__label">{STAT_LABELS[i]}</span>
        <span className="lobby-stats__value">{Math.round(value)}</span>
      </div>
    ))}
  </div>
);

// 剣を持ち替えたときは、武器庫と同じく、チャートと数字を新しい値へなめらかに動かす
// 1vs3 のボスは、試合で倍率を掛けた後の値を受け取る（呼び出し側で bossStats を通す）。
// チャートの上限は超えるので外周で止まる
const StatsPanel = ({ stats }) => {
  const [hp, attack, weight] = useAnimatedValues([stats.hp, stats.attack, stats.weight]);
  return (
    <div className="lobby-stats">
      <RadarChart stats={{ hp, attack, weight }} />
      <StatsList values={[hp, attack, weight]} />
    </div>
  );
};

// ==========================================
// 剣の名前（長い名前も省略せずに出す）
// ==========================================
// 名札の下の行を列の幅いっぱいに使い、1行に入る範囲でできるだけ大きく（19px まで）。幅を測ってから決めるので、大きさは直接付ける
const NAME_SIZE = 19;

const SwordName = ({ name }) => {
  const ref = useRef(null);
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    let alive = true;
    const apply = () => {
      if (!alive) return;
      el.style.fontSize = `${NAME_SIZE}px`;
      const room = el.clientWidth;
      const width = el.scrollWidth;
      if (width > room) el.style.fontSize = `${Math.floor(NAME_SIZE * room / width * 10) / 10}px`;
    };
    apply();
    // 文字の形が読み込み終わると幅が変わるので、合わせ直す
    document.fonts?.ready.then(apply);
    return () => { alive = false; };
  }, [name]);
  return <p ref={ref} className="lobby-col__name">{name}</p>;
};

// ==========================================
// 🌀 柄を合成した剣（押すと回る）
// ==========================================
// spinCount は「この剣が回された回数」で、持ち主が回すたびに全員の画面で1ずつ増える。
// 回数を key にして、増えるたびに回転のアニメーションを最初からやり直させる。
// 画面を開いた時点の回数（base）では回さない（武器庫から戻っただけで回り出さないように）。
// onSpin があるのは自分の剣だけ。ほかの人の剣は押せない。
// hiltOff（独楽モード）：独楽は柄を付けずに戦うので、柄を外して落とす。剣モードへ戻すと付け直す。
// 柄の場所はそのまま空けておき、刀身の位置は動かさない。
const SwordFigure = ({ sword, blade, spinCount, onSpin, hiltOff }) => {
  const [base] = useState(spinCount);
  const Body = onSpin ? 'button' : 'div';
  return (
    <div className="lobby-sword">
      {/* 入室で上から降ってくる・退室で上へ抜けていく動きはこの層で付ける（浮かぶ動き・回転とは別の層） */}
      <div className="lobby-sword__drop">
        <div className="lobby-sword__float">
          <Body
            key={spinCount}
            {...(onSpin ? { type: 'button', onClick: onSpin, title: 'クリックで回転' } : {})}
            className={`lobby-sword__body ${spinCount !== base ? 'is-spinning' : ''}`}
          >
            {blade && <img className="lobby-sword__blade" src={blade} alt="Blade" draggable={false} />}
            <img className={`lobby-sword__hilt ${hiltOff ? 'is-off' : ''}`} src={hiltOf(sword).imageSrc}
              alt={hiltOff ? '' : 'Hilt'} aria-hidden={hiltOff || undefined} draggable={false} />
          </Body>
        </div>
      </div>
    </div>
  );
};

// ==========================================
// 自分の柄の必殺技アイコン（押すと次の柄へ）
// ==========================================
// 替えると柄の画像とアイコンがすぐ替わる。アイコンは柄ごとに作り直して、替わったことが分かるよう小さく弾ませる
const HiltSkillButton = ({ skill, hiltType, disabled, disabledTitle, onNext }) => (
  <button type="button" className="skill__icon lobby-skill-btn" onClick={onNext} disabled={disabled}
    title={disabled ? disabledTitle : `${skill.skillName}（押すと柄を替える）`}
    aria-label={`必殺技：${skill.skillName}。押すと次の柄に替える`}>
    <img key={hiltType} src={skill.skillIcon} alt="" draggable={false} />
  </button>
);

// ロビーの下の帯に出しうるルール名のすべて。名前の欄をいちばん長い名前の幅に合わせ、
// ルールを変えても横の「？」が動かないようにするために使う
const ALL_RULE_LABELS = Object.keys(RULES_OF_STYLE)
  .flatMap(style => RULES_OF_STYLE[style].map(rule => `${STYLE_NAME[style]}・${RULE_NAME[rule]}`));

// ==========================================
// ルール設定（ホスト以外は説明を読むだけ）
// ==========================================
const RuleSheet =({ gameMode, special, canEdit, onGameMode, onSpecial, npcBoss, onNpcBoss, seatsFull, onClose }) => (
  <div className="lobby-veil" onClick={e => { if (e.target === e.currentTarget) onClose(); }}>
    <div className="lobby-sheet" role="dialog" aria-label="ルール設定">
      <h3>いまのルール</h3>
      <p className="lobby-sheet__name">{STYLE_NAME[gameMode]}・<span className="lobby-sheet__special">{RULE_NAME[special]}</span></p>
      <div className="lobby-sheet__desc">
        <p>{STYLE_DESC[gameMode]}</p>
        <p>{RULE_DESC[special]}</p>
      </div>

      <div className="lobby-sheet__set">
        <div className="lobby-sheet__group">
          <b>スタイル</b>
          <div className="lobby-sheet__choices">
            {["0", "1"].map(mode => (
              <button key={mode} type="button" disabled={!canEdit}
                className={`fuda-btn ${gameMode === mode ? 'fuda-btn--on' : 'fuda-btn--off'}`}
                onClick={() => { if (gameMode !== mode) onGameMode(mode); }}>
                {STYLE_NAME[mode]}
              </button>
            ))}
          </div>
        </div>
        <div className="lobby-sheet__group">
          <b>ルール</b>
          <div className="lobby-sheet__choices">
            {RULES_OF_STYLE["0"].map(value => (
              <button key={value} type="button" disabled={!canEdit || !RULES_OF_STYLE[gameMode].includes(value)}
                className={`fuda-btn ${special === value ? 'fuda-btn--on' : 'fuda-btn--off'}`}
                onClick={() => { if (special !== value) onSpecial(value); }}>
                {RULE_NAME[value]}
              </button>
            ))}
          </div>
        </div>
        {/* ボスの行は 1vs3 のときだけ見せる。ほかのルールでも場所を空けておき、ルールを変えても画面の大きさが変わらないようにする */}
        <div className={`lobby-sheet__group ${special === 'solo' ? '' : 'is-hidden'}`} aria-hidden={special !== 'solo'}>
          <b>ボス</b>
          <div className="lobby-sheet__choices">
            {[[false, "プレイヤー"], [true, "NPC"]].map(([value, label]) => (
              // NPC は空いている席を1つ使うので、満席のあいだは NPC に切り替えられない（人間に戻すのはいつでもできる）
              <button key={label} type="button" disabled={special !== 'solo' || !canEdit || (value && seatsFull && !npcBoss)}
                title={value && seatsFull && !npcBoss ? "満席のためNPCを入れられません" : undefined}
                className={`fuda-btn ${npcBoss === value ? 'fuda-btn--on' : 'fuda-btn--off'}`}
                onClick={() => { if (npcBoss !== value) onNpcBoss(value); }}>
                {label}
              </button>
            ))}
          </div>
        </div>
        <p className="lobby-sheet__note">{canEdit ? "" : "ルールを変えられるのはホストだけです"}</p>
      </div>

      <button type="button" className="fuda-btn lobby-sheet__close" onClick={onClose}>閉じる</button>
    </div>
  </div>
);

// ==========================================
// ルール説明：スタイルごとのページに、操作・ルール・必殺技を3列で並べる（文は ruleText.js）
// ==========================================
// 開いたときは今のスタイルのページを出す。今のルールには印を付ける（別のスタイルのページでは付けない）
const RuleGuide = ({ gameMode, special, onClose }) => {
  const [style, setStyle] = useState(gameMode);
  const guide = STYLE_GUIDE[style];
  return (
    <div className="lobby-veil" onClick={e => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="lobby-sheet lobby-guide" role="dialog" aria-label="ルール説明">
        <div className="lobby-guide__head">
          <h3>ルール説明</h3>
          <div className="lobby-guide__tabs" role="tablist">
            {["0", "1"].map(s => (
              <button key={s} type="button" role="tab" aria-selected={s === style}
                className={`lobby-guide__tab ${s === style ? 'is-on' : ''}`} onClick={() => setStyle(s)}>
                {STYLE_NAME[s]}
              </button>
            ))}
          </div>
          <p className="lobby-guide__lead">{STYLE_DESC[style]}</p>
        </div>

        <div className="lobby-guide__cols">
          <section className="lobby-guide__col">
            <h4>操作</h4>
            <dl className="lobby-guide__items">
              {guide.controls.map(c => (
                <div key={c.name}>
                  <dt>{c.name}</dt>
                  <dd>{c.text}<small>PC：{c.keys}</small></dd>
                </div>
              ))}
            </dl>
          </section>

          <section className="lobby-guide__col">
            <h4>ルール</h4>
            <ul className="lobby-guide__list">
              {guide.basics.map(text => <li key={text}>{text}</li>)}
            </ul>
            <h5>選べるルール</h5>
            <dl className="lobby-guide__items">
              {RULES_OF_STYLE[style].map(r => (
                <div key={r}>
                  <dt>{RULE_NAME[r]}{style === gameMode && r === special && <span className="lobby-guide__now">いまのルール</span>}</dt>
                  <dd>{RULE_DESC[r]}{guide.rules[r] && <small>{guide.rules[r]}</small>}</dd>
                </div>
              ))}
            </dl>
          </section>

          <section className="lobby-guide__col">
            <h4>必殺技</h4>
            <p className="lobby-guide__sp">{guide.sp}</p>
            <ul className="lobby-guide__skills">
              {guide.skills.map(s => (
                <li key={s.name}>
                  <span className="lobby-guide__icon"><img src={s.icon} alt="" draggable={false} /></span>
                  <div>
                    <p className="lobby-guide__skill-name"><b>{s.name}</b><small>{s.who}</small></p>
                    <p>{s.desc}</p>
                  </div>
                </li>
              ))}
            </ul>
            <p className="lobby-guide__note">{guide.skillsNote}</p>
          </section>
        </div>

        <button type="button" className="fuda-btn lobby-sheet__close" onClick={onClose}>閉じる</button>
      </div>
    </div>
  );
};

// 列の並び：自分をいつも左端に出し、ほかの人を席の番号順に続ける（空席はその後ろ）
const seatOrder = (players, myId) => {
  const me = players.find(p => p.playerId === myId);
  const others = players.filter(p => p.playerId !== myId).sort((a, b) => a.slotIndex - b.slotIndex);
  return me ? [me, ...others] : others;
};

// 退室した人の列を、剣が上へ抜けていくあいだだけ残しておく時間
const LEAVE_MS = 700;

// ==========================================
// ロビー画面本体
// ==========================================
// 1vs3（soloMode）だけは1人対3人が揃う必要があるので4人ちょうどを待つ。
export default function LobbyScreen({
  view, roomId, isCopied, handleCopyId,
  swordList, mySwordData, equipSword, reorderSwords,
  // 自分の剣の画像の選び方。プライバシーを設定した剣は、相手に見えているのと同じ加工済みの画像を出す
  imageOf = bladeOf,
  onReady, onGameMode, onLivesMode, onSoloMode, onBossPlayer, onNpcBoss, onSpin, onStart, onLeave, goToCrafting, onHilt, error
}) {
  const [draggedIndex, setDraggedIndex] = useState(null);
  const [dragOverIndex, setDragOverIndex] = useState(null);
  const [transition, setTransition] = useState("enter");
  const [isRuleOpen, setIsRuleOpen] = useState(false);
  const [isGuideOpen, setIsGuideOpen] = useState(false);
  const [isLeaveOpen, setIsLeaveOpen] = useState(false);

  // ---- 入退室の演出 ----
  // 名簿が変わったら、前の名簿と比べて、入ってきた人（剣を上から降らせる）と出ていった人（剣を上へ抜けさせ、列をしばらく残す）を見つける。
  // この画面を開いた時点でいた人は降らせない（武器庫から戻っただけで全員が降ってこないように）
  const players = view?.room?.players;
  const [prevPlayers, setPrevPlayers] = useState(players);
  const [arrivals, setArrivals] = useState(() => new Set());
  const [leaving, setLeaving] = useState([]);
  if (players !== prevPlayers) {
    setPrevPlayers(players);
    const now = players ?? [], before = prevPlayers ?? [];
    const added = now.filter(p => !before.some(q => q.playerId === p.playerId));
    const gone = before.filter(p => p.playerId !== view?.localPlayerId && !now.some(q => q.playerId === p.playerId));
    if (added.length) setArrivals(set => new Set([...set, ...added.map(p => p.playerId)]));
    if (gone.length) {
      const order = seatOrder(before, view?.localPlayerId).map(p => p.playerId);
      setArrivals(set => new Set([...set].filter(id => !gone.some(p => p.playerId === id))));
      setLeaving(list => [...list, ...gone.map(p => ({ player: p, index: order.indexOf(p.playerId), key: `leaving-${p.playerId}-${list.length}` }))]);
    }
  }
  useEffect(() => {
    if (!leaving.length) return;
    const timer = setTimeout(() => setLeaving([]), LEAVE_MS);
    return () => clearTimeout(timer);
  }, [leaving]);

  // 入場時のアニメーションタイマー（350msでidleへ）
  useEffect(() => {
    const timer = setTimeout(() => {
      setTransition("idle");
    }, 350);
    return () => clearTimeout(timer);
  }, []);

  const room = view?.room;
  const me = room?.players.find(p => p.playerId === view.localPlayerId);
  if (!room || !me) return null;

  const isHost = view.isHost;
  const gameMode = room.gameMode;
  const livesMode = Boolean(room.livesMode);
  const soloMode = Boolean(room.soloMode);
  const special = soloMode ? 'solo' : livesMode ? 'lives' : 'none';
  const seatLimit = room.seatLimit ?? MAX_PLAYERS;
  const auto = Boolean(room.autoStart);
  // 1vs3 のボスは、ONにした時点ではホスト。ホストが指名し直せる。
  // ※ auto を参照するので、必ず auto の宣言より後に置くこと（前に置くと 1vs3 をONにした
  //   瞬間に初期化前アクセスで描画が落ちる）。
  const bossPlayerId = room.bossPlayerId ?? null;
  // ボスが NPC のあいだはボスを固定する（HostRoom.setBossPlayer も拒む）ので、指名ボタンを出さない
  const npcBoss = Boolean(room.npcBoss);
  const canPickBoss = soloMode && isHost && !auto && !npcBoss;
  const playerCount = room.players.length;
  // ホストは準備完了を押さず、対戦開始を押すことで準備完了とみなす（HostRoom.canStart）ので、いつでも数に入れる
  const isReadyPlayer = p => p.ready || p.playerId === 'p0';
  const readyCount = room.players.filter(isReadyPlayer).length;
  // 入室の途中で、本人の画面にまだロビーが出ていない人の席（RoomSession.withoutUnarrived）
  const joiningSlots = room.joining ?? [];
  const emptySlots = Array.from({ length: seatLimit }, (_, slot) => slot)
    .filter(slot => !room.players.some(p => p.slotIndex === slot));
  const seats = seatOrder(room.players, me.playerId).map(player => ({ slot: player.slotIndex, player }))
    .concat(emptySlots.map(slot => ({ slot, player: null })));
  // 出ていった人の列は、出ていく前の位置に差し込んで残す（列の数が変わらないよう、その分の空席を1つ減らす）
  leaving
    .filter(g => !room.players.some(p => p.playerId === g.player.playerId))
    .sort((a, b) => a.index - b.index)
    .forEach(g => {
      seats.splice(Math.min(g.index, seats.length), 0, { slot: g.player.slotIndex, player: g.player, leavingKey: g.key });
      const lastEmpty = seats.findLastIndex(seat => !seat.player);
      if (lastEmpty >= 0) seats.splice(lastEmpty, 1);
    });
  // 準備完了のあいだは、退室も武器の変更もできない。ランダムマッチ（auto）は準備完了の操作そのものがない。
  const locked = me.ready && !auto;
  const canChangeSword = !me.ready && !auto;
  // ホストが抜けるとロビーそのものがなくなるので、ホストのボタンは「ロビー解散」にする（ランダムマッチは誰がホストか見せないので退室のまま）
  const disbands = isHost && !auto;
  const alone = room.players.every(p => p.playerId === me.playerId || p.npc);

  const autoStatus =
    room.startsInMs == null ? '対戦相手を待っています'
    : room.startsInMs <= 10000 ? 'まもなく開始します'
    : `${Math.ceil(room.startsInMs / 1000)}秒以内に開始します`;

  // 1vs3 は4人ちょうどでしか成立しないので、不足している間は人数を出して待つ。
  const soloShortage = soloMode ? SOLO_MODE_PLAYERS - playerCount : 0;

  const status = auto ? autoStatus
    // 入室の途中の人は準備完了を出せないので、開始できない理由として先に出す
    : joiningSlots.length ? '参加者の入室手続き中です'
    // NPC ボスも1人に数える。NPC の有無で文を変えない
    : soloShortage > 0 ? `1vs3 にはプレイヤーが${SOLO_MODE_PLAYERS}人必要です（あと${soloShortage}人）`
    : soloMode && !bossPlayerId ? 'ボスを指名してください'
    : playerCount < MIN_PLAYERS ? '参加者を待っています'
    : readyCount < playerCount ? `準備完了 ${readyCount} / ${playerCount}人`
    : room.swordsLoading ? 'プレイヤーの剣の情報を読み込んでいます'
    : isHost ? '対戦を開始できます'
    : 'ホストの開始を待っています';

  // 画面遷移（武器庫へ向かう際のフェードアウト）
  const handleGoToCrafting = (target) => {
    if (transition !== "enter" && transition !== "idle") return;
    setTransition("exit-back");
    setTimeout(() => goToCrafting(target), 300);
  };

  // ルールは「一本勝負・オールスター（残機制）・1vs3」から一つ。残機制と1vs3はどちらかをONにすると、もう一方は自動で外れる。
  const handleSpecial = (value) => {
    if (value === 'lives') onLivesMode(true);
    else if (value === 'solo') onSoloMode(true);
    else if (livesMode) onLivesMode(false);
    else if (soloMode) onSoloMode(false);
  };

  // ドラッグ＆ドロップ並び替え処理
  const handleDragStart = (e, index) => {
    if (!swordList[index] || me.ready || auto) {
      e.preventDefault();
      return;
    }
    setDraggedIndex(index);
    e.dataTransfer.setData("text/plain", index.toString());
    e.dataTransfer.effectAllowed = "move";
  };

  const handleDragOver = (e, index) => {
    e.preventDefault();
    e.dataTransfer.dropEffect = "move";
    if (dragOverIndex !== index) {
      setDragOverIndex(index);
    }
  };

  const handleDragLeave = () => {
    setDragOverIndex(null);
  };

  const handleDrop = (e, targetIndex) => {
    e.preventDefault();
    setDragOverIndex(null);

    const sourceIndexStr = e.dataTransfer.getData("text/plain");
    let sourceIndex = sourceIndexStr !== "" ? parseInt(sourceIndexStr, 10) : draggedIndex;

    if (
      sourceIndex === null ||
      sourceIndex === undefined ||
      isNaN(sourceIndex) ||
      me.ready ||
      auto
    ) {
      setDraggedIndex(null);
      return;
    }

    if (!swordList[sourceIndex]) {
      setDraggedIndex(null);
      return;
    }

    let actualTargetIndex = targetIndex;
    if (actualTargetIndex >= swordList.length) {
      actualTargetIndex = swordList.length - 1;
    }

    if (sourceIndex === actualTargetIndex) {
      setDraggedIndex(null);
      return;
    }

    const newList = [...swordList];
    const [movedItem] = newList.splice(sourceIndex, 1);
    newList.splice(actualTargetIndex, 0, movedItem);

    if (typeof reorderSwords === 'function') {
      reorderSwords(newList);
    }

    setDraggedIndex(null);
  };

  const handleDragEnd = () => {
    setDraggedIndex(null);
    setDragOverIndex(null);
  };

  // フェードイン・フェードアウト用アニメーションクラス
  const animClass = transition === "exit-back" ? "page-exit-back" :
                    transition === "exit-forward" ? "page-exit-forward" :
                    transition === "idle" ? "" : "page-enter-forward";

  // 自分の装備スロット：押して持ち替え、ドラッグで並び替え
  const renderMySlots = () => [0, 1, 2].map(index => {
    const sword = swordList[index];
    const isTarget = dragOverIndex === index;
    if (!sword) {
      return (
        <div
          key={`empty-${index}`}
          className={`lobby-slot is-empty ${isTarget ? 'is-target' : ''}`}
          data-n={index + 1}
          onDragOver={(e) => handleDragOver(e, index)}
          onDragLeave={handleDragLeave}
          onDrop={(e) => handleDrop(e, index)}
        >
          空き
        </div>
      );
    }
    const isEquipped = mySwordData?.id === sword.id;
    return (
      <div
        key={sword.id}
        role="button"
        tabIndex={canChangeSword ? 0 : -1}
        aria-label={`剣${index + 1}に持ち替える`}
        className={`lobby-slot ${isEquipped ? 'is-equipped' : ''} ${canChangeSword ? 'is-usable' : ''} ${!canChangeSword && !isEquipped ? 'is-dim' : ''} ${draggedIndex === index ? 'is-dragging' : ''} ${isTarget ? 'is-target' : ''}`}
        data-n={index + 1}
        draggable={canChangeSword}
        onDragStart={(e) => handleDragStart(e, index)}
        onDragOver={(e) => handleDragOver(e, index)}
        onDragLeave={handleDragLeave}
        onDrop={(e) => handleDrop(e, index)}
        onDragEnd={handleDragEnd}
        onClick={() => { if (canChangeSword) equipSword(sword); }}
        onKeyDown={(e) => { if (canChangeSword && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); equipSword(sword); } }}
      >
        {isEquipped && <EnsoInk variant="rack" className="lobby-slot__enso" />}
        <img src={imageOf(sword)} alt="" draggable={false} />
      </div>
    );
  });

  const renderColumn = ({ slot, player, leavingKey }) => {
    if (!player) {
      const joining = joiningSlots.includes(slot);
      return (
        <div key={`seat-${slot}`} className={`lobby-col lobby-col--empty ${joining ? 'is-joining' : ''}`} style={{ '--pc': 'var(--kasure)' }}>
          <div className="lobby-col__tag"><span className="lobby-col__who">{slot + 1}P</span></div>
          <span className="lobby-col__wait">{joining ? '入室手続中' : '参加を待っています'}</span>
        </div>
      );
    }

    const isMe = !leavingKey && player.playerId === me.playerId;
    // 自分の剣は手元のデータ（柄の補正をここで足す）。ほかの人の剣は、補正済みの値が送られてくるのでそのまま出す。
    // 独楽モードは柄の補正を外して戦うので（HostRoom.js の swordForGameMode）、剣本体の値を出す。
    // 補正前の値を送ってこない古いクライアントの剣だけは、補正込みのまま出す（試合でもその値で戦う）。
    const sword = isMe && mySwordData ? mySwordData : player.swordData;
    const isTopMode = gameMode === "1";
    let swordStats;
    if (isMe && mySwordData) {
      swordStats = isTopMode ? getBaseStats(mySwordData) : getFinalStats(mySwordData);
    } else {
      const receivedStats = { hp: sword.hp, attack: sword.attack, weight: sword.weight };
      swordStats = isTopMode ? (sword.base ?? receivedStats) : receivedStats;
    }
    const isBoss = soloMode && player.playerId === bossPlayerId;
    // 1vs3 のボスは試合で HP・攻撃に倍率が掛かるので、その値を出す（HostRoom.js の SOLO_BUFF）
    const stats = isBoss ? bossStats(swordStats) : swordStats;
    const isPresent = player.connected && player.inLobby;
    // NPC は準備完了を自分で出せない代わりに、いつでも準備完了として名簿に入っている（HostRoom.makeNpc）
    const isReady = player.npc || (!auto && isReadyPlayer(player) && isPresent);
    const waitLabel = !player.connected ? "切断" : !player.inLobby ? "結果\n確認中" : "準備\n中";
    // 名札は幅が限られるので、自分の列は「あなた」だけにする（自分がホストかどうかは対戦開始ボタンの有無で分かる）。
    const role = isMe ? "あなた" : player.npc ? "NPC" : player.playerId === 'p0' ? "ホスト" : "";
    const photo = isMe && mySwordData ? imageOf(sword) : bladeOf(sword);

    return (
      <div
        key={leavingKey ?? player.playerId}
        className={`lobby-col ${isMe ? 'is-me' : 'is-other'} ${isReady ? 'is-ready' : ''} ${isBoss ? 'is-boss' : ''} ${arrivals.has(player.playerId) && !leavingKey ? 'is-arriving' : ''} ${leavingKey ? 'is-leaving' : ''}`}
        aria-hidden={leavingKey ? true : undefined}
        style={{ '--pc': PLAYER_COLORS[player.slotIndex], '--seat': player.slotIndex }}
      >
        {isMe && <div className="lobby-col__light" aria-hidden="true" />}
        <div className="lobby-col__photo">{photo && <img src={photo} alt="" draggable={false} />}</div>

        <div className="lobby-col__tag">
          <span className="lobby-col__who">{player.slotIndex + 1}P{role && <small>{role}</small>}</span>
          <SwordName name={sword.name} />
        </div>

        {soloMode && (
          <div className="lobby-col__boss">
            {isBoss ? <span className="lobby-bossmark">ボス</span>
              : canPickBoss && (
                <button type="button" className="fuda-btn fuda-btn--sm" onClick={() => onBossPlayer(player.playerId)}>
                  ボスにする
                </button>
              )}
          </div>
        )}

        <div className="lobby-stage">
          <SwordFigure sword={sword} blade={photo} spinCount={view.spins?.[player.playerId] ?? 0} onSpin={isMe ? onSpin : undefined}
            hiltOff={gameMode === "1"} />
          <StatsPanel stats={stats} />

          <div className="lobby-side">
            {auto ? (
              isMe && <span className="lobby-side__note">この装備で<br />参戦します</span>
            ) : (
              <>
                {isReady
                  ? <span key="done" className="lobby-seal lobby-seal--done">{"準備\n完了"}</span>
                  : <span key="wait" className="lobby-seal lobby-seal--wait">{waitLabel}</span>}
              </>
            )}
          </div>
        </div>

        <div className="lobby-row">
          {isMe ? (
            // 自分の下段：左に手持ちの剣、右に必殺技のアイコン（柄の技は押すと次の柄へ。独楽は全員共通の技なので替えない）
            <>
              <div className="lobby-slots">{renderMySlots()}</div>
              <span className="lobby-skills">
                {skillsOf(sword, gameMode, isBoss).map((skill, i) => i === 0 && !isTopMode ? (
                  <HiltSkillButton key="hilt" skill={skill} hiltType={sword.hiltType || "0"}
                    disabled={!canChangeSword} disabledTitle={me.ready ? "準備完了のあいだは柄を替えられません" : skill.skillName}
                    onNext={() => onHilt(nextHiltOf(sword))} />
                ) : (
                  <span key={skill.skillName} className="skill__icon" title={skill.skillName}>
                    <img src={skill.skillIcon} alt={`必殺技：${skill.skillName}`} draggable={false} />
                  </span>
                ))}
              </span>
            </>
          ) : (
            <>
              <span className="lobby-count">
                剣{'\u3000'}<span>{swordCountOf(player.swordData)}</span> / 3
              </span>
              <span className="lobby-skills">
                {skillsOf(sword, gameMode, isBoss).map(skill => (
                  <span key={skill.skillName} className="skill__icon" title={skill.skillName}>
                    <img src={skill.skillIcon} alt={`必殺技：${skill.skillName}`} draggable={false} />
                  </span>
                ))}
              </span>
            </>
          )}
        </div>
      </div>
    );
  };

  // ロビーID（ランダムマッチは対戦形式）。見出しの帯の右に出す
  const lobbyId = (
    <div className="lobby-id">
      {auto ? (
        <div><small>対戦形式</small><b className="is-random">ランダムマッチ</b></div>
      ) : (
        <>
          <div><small>ロビーID</small><b>{roomId || "----"}</b></div>
          <button
            type="button"
            className={`fuda-btn lobby-copy ${isCopied ? 'fuda-btn--on' : ''}`}
            onClick={handleCopyId}
            aria-label={isCopied ? "コピーしました" : "ロビーIDをコピー"}
          >
            {isCopied
              ? <svg viewBox="0 0 16 16" aria-hidden="true"><path d="M2 8.5l4 4 8-9" /></svg>
              : <svg viewBox="0 0 16 16" aria-hidden="true"><rect x="5.5" y="5.5" width="9" height="9" /><path d="M10.5 2.5h-9v9" /></svg>}
            コピー
          </button>
        </>
      )}
    </div>
  );

  return (
    // この画面は16:9の舞台（Stage16x9）の中に出る。上に錬成・武器庫と同じ見出しの帯、その下の残りの中央にロビーを置く
    <div className={`lobby-screen ${animClass}`}>
      <header className="lobby-header">
        <button
          type="button"
          className="brush-link"
          // ロビーに自分しかいない（NPCを除く）ときの解散は、困る人がいないので確かめずにすぐ抜ける
          onClick={() => { if (disbands && alone) onLeave(); else setIsLeaveOpen(true); }}
          disabled={locked}
          title={locked ? `準備完了のあいだは${disbands ? "解散" : "退室"}できません` : undefined}
        >
          {disbands ? "ロビー解散" : "退室する"}
        </button>
        {/* 人数は題のすぐ右に添える（題は帯の真ん中のまま） */}
        <div className="lobby-header__title">
          <h1>対戦ロビー</h1>
          <span className="lobby-header__count">人数{'\u3000'}<span>{playerCount}</span> / {seatLimit}</span>
        </div>
        {lobbyId}
      </header>

      <div className="lobby-main">
        <div className="lobby">

          <div className="lobby-cols" style={{ '--seats': seatLimit }}>
            {seats.map(renderColumn)}
          </div>

          {/* エラーは列のすぐ下（フッターの帯の上）に出す */}
          {error && (
            <p className="lobby-error" style={styles.errorMessage}>{error}</p>
          )}

          {/* フッター：左に武器庫へ、中央に対戦開始、右にルール */}
          <div className="lobby-bar" style={{ '--seats': seatLimit }}>
            {/* 左：武器庫へ。タイトルの「武器庫を開く」と同じ墨のボタン
                （準備完了のあいだは押せない。ランダムマッチは持ち替えができないので出さない） */}
            <div className="lobby-armory">
              {!auto && (
                <InkButton
                  fit
                  onClick={() => handleGoToCrafting("LOBBY")}
                  disabled={me.ready}
                  title={me.ready ? "準備完了のあいだは武器を変えられません" : undefined}
                >
                  武器庫へ<span className="lobby-armory__sub">（剣の追加など）</span>
                </InkButton>
              )}
            </div>

            <div className="lobby-mid">
              {/* 中央は「今やること」のボタン。ホストは対戦開始、ほかの人は準備完了（押した後は控えめな準備取消）。
                  ランダムマッチは操作がないので、同じ大きさの見えないボタンで帯の高さ（＝列の高さ）をそろえる。
                  準備完了は対戦開始と同じく墨を出して脈打たせる（墨は黒）。押した後の準備取消は薄く墨を敷くだけにとどめる */}
              {isHost && !auto ? (
                <InkButton variant="shu" lit={view.canStart} onClick={onStart} disabled={!view.canStart}>
                  {/* 全員の準備はそろったが剣の受け渡しを待っている間は、押せない理由が分かるよう対戦準備中と出す（点は錬成中と同じく順に灯す） */}
                  {room.swordsLoading ? <span className="lobby-wait">対戦準備中<i>.</i><i>.</i><i>.</i></span> : "対戦開始"}
                </InkButton>
              ) : !auto ? (
                <InkButton variant={me.ready ? "usuzumi" : "sumi"} lit={!me.ready} rest={me.ready} onClick={() => onReady(!me.ready)}>
                  {me.ready ? "準備取消" : "準備完了"}
                </InkButton>
              ) : (
                <div className="lobby-mid__ghost" aria-hidden="true">
                  <InkButton variant="shu" disabled tabIndex={-1}>対戦開始</InkButton>
                </div>
              )}
              <p className="lobby-mid__status">{status}</p>
            </div>

            {/* ルール説明は、いまのルールの名前の横の「？」（丸い線だけ）。ルール設定の札とは形と場所を分けて、
                同じ札が2枚並んで見分けにくかったのを避ける。
                名前の欄は、出しうる名前をすべて見えないまま重ねておき、いちばん長い名前の幅に固定する（「？」を動かさない） */}
            <div className="lobby-rule">
              <div className="lobby-rule__now">
                <small>ルール</small>
                <span className="lobby-rule__name">
                  <span className="lobby-rule__label">
                    <b>{STYLE_NAME[gameMode]}・{RULE_NAME[special]}</b>
                    {ALL_RULE_LABELS.map(label => <b key={label} className="lobby-rule__sizer" aria-hidden="true">{label}</b>)}
                  </span>
                  <button type="button" className="lobby-rule__help" aria-label="ルール説明" title="ルール説明"
                    onClick={() => setIsGuideOpen(true)}>？</button>
                </span>
              </div>
              <button type="button" className="fuda-btn" onClick={() => setIsRuleOpen(true)}>ルール設定</button>
            </div>
          </div>
        </div>
      </div>

      {isLeaveOpen && (disbands ? (
        <ConfirmSheet title="ロビーを解散しますか？" confirmLabel="解散する"
          onConfirm={onLeave} onCancel={() => setIsLeaveOpen(false)}>
          参加している全員がロビーから退出します。
        </ConfirmSheet>
      ) : (
        <ConfirmSheet title="ロビーから退室しますか？" confirmLabel="退室する"
          onConfirm={onLeave} onCancel={() => setIsLeaveOpen(false)}>
          タイトルに戻ります。
        </ConfirmSheet>
      ))}

      {isGuideOpen && <RuleGuide gameMode={gameMode} special={special} onClose={() => setIsGuideOpen(false)} />}

      {isRuleOpen && (
        <RuleSheet
          gameMode={gameMode}
          special={special}
          canEdit={isHost && !auto}
          onGameMode={onGameMode}
          onSpecial={handleSpecial}
          npcBoss={npcBoss}
          onNpcBoss={onNpcBoss}
          seatsFull={playerCount >= seatLimit}
          onClose={() => setIsRuleOpen(false)}
        />
      )}
    </div>
  );
}
