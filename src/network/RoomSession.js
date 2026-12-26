import { HostRoom, MAX_PLAYERS, PROTOCOL_VERSION, SOLO_BUFF, swordForGameMode, validateSword } from './HostRoom.js';

const ACTIVE = ['LOADING', 'COUNTDOWN', 'PLAYING'];
// 自動開始の部屋のタイミング。席が埋まれば少し待って開始し、埋まらなければ人数を切り上げる。
export const AUTO_START_DELAY = 3000;
export const FILL_TIMEOUT = 60000;
// 通信が遅いと剣画像(ROSTER)の受信完了がAUTO_START_DELAYより遅れ、猶予が
// 実質ゼロのまま開始してしまうことがあった。受信完了からも別途この分だけ待つ。
export const ASSETS_READY_DELAY = 3000;
// ロビーで剣を回す合図を、同じ人から受け付ける最短間隔。回転1回（0.6秒）より少し短くしてある。
export const SPIN_INTERVAL = 500;
// 自分の画面で次に回せるまでの時間。回転1回の長さと同じにして、回っている途中に重ねて回せないようにする。
export const SPIN_DURATION = 600;
// 演出を見終えた知らせ（INTRO_DONE）が誰かから届かなくても、ホストの演出が終わってからこれだけ待ったら始める
export const INTRO_WAIT_LIMIT = 8000;
// ゲスト：準備完了を押してからホストの返事が来るまで、押した結果を先に出しておく最長の時間
export const READY_PENDING_MS = 3000;
// 対戦開始の演出（ロード画面を兼ねる）。ロビーを LOBBY_FADE_MS で消してから演出を出し、
// 演出を最低 MATCH_INTRO_MS 見せてから Unity のカウントダウンに入る。全員の読み込みが遅ければ、それを待つ。
// 画面側（MatchIntro）も同じ値で数える。
export const LOBBY_FADE_MS = 250;
export const MATCH_INTRO_MS = 4500;
// SYNC の送信待ち(まだ送り出せていないデータ)がこれより多い相手には、新しい SYNC を足さない(バイト)。
// SYNC は毎回全員の状態が丸ごと入っているので、詰まっている間の古いものは送らず、空いた時に最新の1つだけ送る。
// 弱い回線で古い SYNC が列に並び続け、遅れが0.5秒以上に膨らむのを防ぐ
export const SYNC_BACKLOG_BYTES = 4096;
// 相手から何も届かない時間がこれだけ続いたら、切れたとみなす
export const SILENCE_LIMIT = 10000;
// つないでから入室（ゲストは ACCEPT、ホストは JOIN）が済むまでの上限。届き続けていても、これを過ぎたら切る。
// 入室待ちの接続は部屋の席を1つ押さえているので、黙っている相手がほかの人の入室を長く邪魔しないようにする
export const JOIN_LIMIT = 30000;
// 剣画像は ROSTER でしか配らない。STATE は同じ形のまま imageStr だけを落とす。
// 残機モードの swords[] は3本それぞれが画像を持つので、そこまで潜って削る。
// ここを浅く削ると STATE 1通が数MBになり、心拍が詰まって接続が切れる。
const stripImages = sword => {
  const stats = { ...sword };
  delete stats.imageStr;
  if (Array.isArray(stats.swords)) stats.swords = stats.swords.map(slot => {
    const copy = { ...slot };
    delete copy.imageStr;
    return copy;
  });
  return stats;
};
const withoutImages = room => ({ ...room,
  players: room.players.map(p => ({ ...p, swordData: stripImages(p.swordData) })) });

// 剣画像の並び（[装備中の1枚, 手持ちの1本目, 2本目, 3本目]）。ROSTER で同じ画像を配り直さないために、配った画像と比べる
const imagesOf = sword => [sword?.imageStr ?? '',
  ...(Array.isArray(sword?.swords) ? sword.swords.map(slot => slot?.imageStr ?? '') : [])];

const sameImages = (a, b) => !!a && !!b && a.length === b.length && a.every((image, i) => image === b[i]);

// 送る剣データから、相手がもう持っている画像を抜く。known は相手が持っている画像の並び（imagesOf の形、何も無ければ null）。
// ▼【修正】装備中の1枚（imageStr）は、手持ちのうち装備中の1本（swords[equippedIndex]）と同じ画像なので、
// 以前は同じ画像を1人あたり2枚ずつ送っていた。同じなら手持ちの側を省き、受け取った側で写す（fillEquippedSlot）。
// mainOnly：入室のときは装備中の1本だけを送り、ほかの手持ちの剣の画像は後回しにする（ロビーには装備中の剣と本数しか出ない）
const imagesToSend = (sword, known = null, mainOnly = false) => {
  const images = imagesOf(sword);
  const equipped = sword.equippedIndex ?? 0;
  const out = stripImages(sword);
  const sendMain = !known || known[0] !== images[0];
  if (sendMain) out.imageStr = images[0];
  if (Array.isArray(sword.swords)) {
    out.swords = out.swords.map((slot, i) => {
      const image = images[i + 1];
      if (mainOnly && i !== equipped) return slot; // 後回し（試合の前に送る）
      if (i === equipped && sendMain && image === images[0]) return slot; // 装備中の1枚から写してもらう
      // 装備中の1枚を送るのに装備中の1本の画像がそれと違うときは、写し間違えないよう一緒に送る
      const needed = !known || known[i + 1] !== image || (i === equipped && sendMain);
      return needed ? { ...slot, imageStr: image } : slot;
    });
  }
  return out;
};
// imagesToSend で送ったあとに、相手が持っている画像の並び（後回しにした剣は、前から持っているもののまま）
const imagesAfterSend = (sword, known = null, mainOnly = false) => imagesOf(sword).map((image, i) =>
  (mainOnly && i > 0 && i - 1 !== (sword.equippedIndex ?? 0) ? known?.[i] ?? '' : image));

// 手持ちの剣のうち、画像がまだ届いていないもの（入室のときに後回しにした剣）があるか
const missingSlotImages = sword => Array.isArray(sword?.swords) && sword.swords.some(slot => slot && !slot.isEmpty && !slot.imageStr);

// 受け取った剣データで、装備中の1本の画像が省かれていたら、装備中の1枚から写す（imagesToSend の逆）。
// 装備中の1枚が載っていない（画像を抜いた）データでは、手元の画像のままにする
const fillEquippedSlot = (sword, incoming) => {
  const equipped = sword?.equippedIndex ?? 0;
  const slot = Array.isArray(sword?.swords) ? sword.swords[equipped] : null;
  if (!incoming?.imageStr || !slot || slot.isEmpty || incoming.swords?.[equipped]?.imageStr !== undefined) return sword;
  return { ...sword, swords: sword.swords.map((s, i) => (i === equipped ? { ...s, imageStr: incoming.imageStr } : s)) };
};

// 画像を抜いた STATE が、ROSTER で受け取った画像を消してしまわないように重ねる。
// swords[] はスロットの位置そのものが意味を持つので、添字で対応させる。
const mergeSword = (previous, next) => {
  const merged = { ...previous, ...next };
  if (Array.isArray(next?.swords)) {
    merged.swords = next.swords.map((slot, i) => ({ ...previous?.swords?.[i], ...slot }));
  }
  return merged;
};

// Transport adapter for PeerJS DataConnection. Time is injected so barriers,
// disconnects and retransmission can be tested without browser timers.
// ホストがロビーを解散したときにゲストへ残す理由。画面側はこれを見て「解散されました」のお知らせを出す
export const HOST_CLOSED_MESSAGE = 'ホストがロビーを解散しました。';

export class RoomSession {
  constructor({ isHost = false, roomEpoch = '', seatLimit, autoStart = false, gameMode = '0', livesMode = false,
    soloMode = false, sword,
    now = () => performance.now(), random = Math.random, onChange = () => {}, onUnity = () => {} }) {
    this.isHost = isHost;
    this.epoch = roomEpoch;
    this.sword = validateSword(sword);
    this.now = now;
    // 時計と同じく乱数も注入する。開始時のスポーン順とボスの抽選をテストから固定できるようにするため。
    this.random = random;
    this.onChange = onChange;
    this.onUnity = onUnity;
    this.host = isHost
      ? new HostRoom({ roomEpoch, hostSword: sword, seatLimit, autoStart, gameMode, livesMode, soloMode })
      : null;
    this.localPlayerId = isHost ? 'p0' : null;
    this.links = new Map();
    this.room = this.host?.snapshot() ?? null;
    this.result = null;
    this.resultPlayers = [];
    this.sync = null;
    this.closed = false;
    this.error = '';
    this.assetVersion = 0;
    this.loadDeadline = Infinity;
    this.lastHeartbeat = -Infinity;
    // ゲスト：ホストとの往復時間(ms)の直近の記録。最小を Unity に渡し、再生をホストの画面に合わせる
    this.rtts = [];
    this.sequence = 0;
    // 電波が弱いと必殺技ボタンの1回送信がホストに届かず、SPは満タン表示のままボタンが
    // 反応しなくなって見える。ホスト側はseqで重複を弾くので、届くまで安全に再送できる。
    this.pendingUltimate = null;
    this.autoStartAt = null;
    this.gatheredAt = null;
    this.fullAt = null;
    this.readyAt = null;
    // ロビーで誰かが剣を回した回数（playerId → 回数）。部屋の状態ではなく演出の合図なので、
    // HostRoom には持たせず、revision も進めない。画面は回数が増えたのを見て剣を回す。
    this.spins = {};
    // 直近に開始を取り消した試合とその理由。画面はこれを見て、ロビーに戻った理由をお知らせする
    this.aborted = null;
    // 全員の読み込みが済んだが、開始の演出がまだ終わっていないので、カウントダウンを待たせている試合
    this.pendingBegin = null;
    this.beginAt = 0;
    // ホスト：開始の演出を見終えた人（playerId）。全員そろうまでカウントダウンを待たせる
    this.introDone = new Set();
    // ホスト：カウントダウンを始めた試合。部屋の状態（countdownBegun）に載せて配り、画面はこれを見て演出を消す
    this.begunMatchId = null;
    // ゲスト：準備完了を押したがホストの返事がまだの間の、押した結果 { ready, readyVersion, until }
    this.pendingReady = null;
    // ゲスト：ホストが持っている自分の剣の画像（imagesOf の形）。持っていない画像だけを送る（sendSword）
    this.hostHas = null;
  }

  // 全員の武器データ(画像込み)がReact側に届いたという事実(assetAck)だけでは、
  // Unity(WebGL)側がまだそれを取り込み終えているとは限らない。オートスタート(ランダム
  // マッチ)側は前々からこれを踏まえてASSETS_READY_DELAY分の余裕を入れており、手動の
  // 部屋(ロビーでホストがStartを押す形)にはその余裕が無かったため、通信が遅いと
  // 「SPが溜まっていないのに必殺技ボタンが出た状態」でPLAYINGへ突入することがあった。
  // 手動・オートスタート問わず同じ基準で使えるよう、ここで一本化する。
  // 猶予（readyAt）は「全員に武器データが届いた時点」から数える。準備完了が出そろった時点からではない。
  // 準備完了を待っているあいだに猶予は過ぎているのが普通なので、最後の1人が準備完了にした瞬間に
  // 開始できる。武器を変えた・人が入ったなどで配り直したときは、届き直してからもう一度待つ。
  assetsDelivered() {
    return !this.closed && [...this.links.values()].every(l => l.playerId && l.assetAck === this.assetVersion);
  }
  // ▼【新規追加】入室は装備中の1本の画像だけで済ませ、ほかの手持ちの剣の画像は後から受け渡す（imagesToSend の mainOnly）。
  // 試合ではすべての剣を使う（残機の持ち替え・分身の見た目）ので、全員の剣がそろって全員に配り終えるまでは開始しない
  assetsReady() {
    return this.assetsDelivered() && !this.joining() && !this.imagesPending() &&
      this.host.players.every(p => !missingSlotImages(p.swordData));
  }
  // ホスト：入室の途中の人（剣画像入りの ROSTER をまだ受け取り終えていない人）がいるか
  joining() { return this.host.players.some(p => p.arrived === false); }
  // ホスト：まだ誰かに配っていない剣画像があるか（入室の途中の人がいる間に後回しにした分も含む）
  imagesPending() {
    return [...this.links.values()].some(link => link.playerId && this.host.players.some(p =>
      p.playerId !== link.playerId && !sameImages(link.sentImages.get(p.playerId), imagesOf(p.swordData))));
  }
  assetsBaseReady() {
    return !!this.host?.canStart() && this.assetsReady();
  }

  view() {
    return { room: this.withPendingReady(this.withoutUnarrived(this.room)), localPlayerId: this.localPlayerId, isHost: this.isHost,
      result: this.result, resultPlayers: this.resultPlayers, sync: this.sync, closed: this.closed, error: this.error,
      spins: this.spins, aborted: this.aborted,
      canStart: this.assetsBaseReady() && this.readyAt != null && this.now() - this.readyAt >= ASSETS_READY_DELAY };
  }
  // まだ ROSTER を受け取り終えていない人（本人の画面は「接続中」のまま）は、ロビーの画面に出さない。
  // 本人の画面にロビーが出るのと同じころに、ほかの人のロビーにも剣が入ってくるようにするため。
  // 自分自身は必ず残す。外した人の席は joining に載せ、画面はそこに「入室しています」と出す
  // （開始できない理由が見えないまま、開始ボタンだけが押せなくなるのを避ける）。
  // 同じ名簿からは同じものを返す（画面は名簿が変わったかを参照の違いで見ている）
  withoutUnarrived(room) {
    const hidden = p => p.arrived === false && p.playerId !== this.localPlayerId;
    if (!room?.players.some(hidden)) return room;
    if (this.shownRoom?.source !== room) {
      this.shownRoom = { source: room, room: { ...room, players: room.players.filter(p => !hidden(p)),
        joining: room.players.filter(hidden).map(p => p.slotIndex) } };
    }
    return this.shownRoom.room;
  }
  // ゲスト：押した準備完了を、ホストの返事を待たずに自分の欄へ映す。
  // 返事を待つと回線しだいで切り替わりが遅れ、押せていないと思って押し直してしまう
  withPendingReady(room) {
    const pending = this.pendingReady;
    if (!pending || !room) return room;
    return { ...room, players: room.players.map(p => p.playerId === this.localPlayerId ? { ...p, ready: pending.ready } : p) };
  }
  // ホストの返事が届いた（押したとおりになった）・準備完了が取り消された（readyVersion が進んだ）・時間切れのどれかで、先出しをやめる
  settlePendingReady() {
    const pending = this.pendingReady;
    if (!pending) return;
    const mine = this.room?.players.find(p => p.playerId === this.localPlayerId);
    if (!mine || mine.ready === pending.ready || this.room.readyVersion !== pending.readyVersion || this.now() >= pending.until) {
      this.pendingReady = null;
    }
  }
  notify() { this.onChange(this.view()); }
  command(method, data) { this.onUnity({ method, data }); }

  send(link, type, data = {}) {
    if (!link.conn.open) return;
    const packet = { ...data, type, protocolVersion: PROTOCOL_VERSION, roomEpoch: this.epoch };
    if (type === 'SYNC' && this.backlogged(link)) { link.pendingSync = packet; this.watchDrain(link); return; }
    try { link.conn.send(packet); } catch { this.disconnected(link); link.conn.close(); }
  }
  // 送信待ちがたまっているか。PeerJS 自身の待ち行列(bufferSize)と、WebRTC の送り出し待ち(bufferedAmount)の両方を見る
  backlogged(link) {
    return link.conn.bufferSize > 0 || (link.conn.dataChannel?.bufferedAmount ?? 0) > SYNC_BACKLOG_BYTES;
  }
  // 送信待ちが減ったらすぐ最新の SYNC を送れるよう、WebRTC の「減った」知らせを一度だけ登録する(pump の 250ms を待たない)
  watchDrain(link) {
    const channel = link.conn.dataChannel;
    if (!channel || link.drainWatched) return;
    link.drainWatched = true;
    channel.bufferedAmountLowThreshold = SYNC_BACKLOG_BYTES;
    channel.addEventListener('bufferedamountlow', () => this.flushPendingSync(link));
  }
  flushPendingSync(link) {
    if (!link.pendingSync || this.backlogged(link)) return;
    const sync = link.pendingSync; link.pendingSync = null;
    if (sync.matchId === this.room?.matchId && ['COUNTDOWN', 'PLAYING'].includes(this.room.phase)) this.send(link, 'SYNC', this.payload(sync));
  }
  broadcast(type, data) { for (const link of this.links.values()) if (link.playerId) this.send(link, type, data); }

  attach(conn) {
    if (this.closed) { conn.close(); return; }
    // sentImages: この相手に ROSTER で配った剣画像（playerId → imagesOf）。同じ画像は二度送らない（rosterFor）
    const link = { conn, attachedAt: this.now(), lastSeen: this.now(), playerId: null, assetAck: -1, resultAck: null, lastResult: 0,
      sentImages: new Map() };
    if (this.isHost && !this.host.reserve(conn.peer)) {
      const reject = () => { this.send(link, 'REJECT', { reason: '部屋が満員、または対戦中です。' }); conn.close(); };
      if (conn.open) reject(); else conn.on('open', reject);
      return;
    }
    if (!this.isHost && this.links.size) { conn.close(); return; }
    this.links.set(conn.peer, link);
    // ▼【修正】大きなメッセージ（剣画像入りの ROSTER・JOIN）は、PeerJS が約16KBずつに切って送り、全部届くまで 'data' にならない。
    // 回線が細いと届き終わるまで数十秒かかり、その間は生存確認(PING)も後ろに並んで届かないため、
    // 生きているのに10秒で切断扱いになっていた。下の通信路に切れ端が1つ届くたびに、生きていると記録する
    const watchArrivals = () => conn.dataChannel?.addEventListener('message', () => { link.lastSeen = this.now(); });
    if (conn.open) watchArrivals(); else conn.on('open', watchArrivals);
    conn.on('data', data => this.receive(link, data));
    conn.on('close', () => this.disconnected(link));
    conn.on('error', () => { this.disconnected(link); conn.close(); });
    if (!this.isHost) {
      // 入室は装備中の1本の画像だけで申し込む。ほかの手持ちの剣は、ロビーに入れてから送る（sendSword）
      const join = () => {
        this.send(link, 'JOIN', { swordData: imagesToSend(this.sword, null, true) });
        this.hostHas = imagesAfterSend(this.sword, null, true);
      };
      if (conn.open) join(); else conn.on('open', join);
    }
  }

  // 全員が準備完了なのに、剣の受け渡し（と受け取ってからの猶予）が済まず開始できない間。
  // ゲストの画面にも出すので、部屋の状態に載せて配る。
  swordsLoading() {
    return !!this.host?.canStart() && !this.view().canStart;
  }

  publish(withAssets = false) {
    // 入室の途中の人がいる間に後回しにした剣画像は、入室が済んだ（または途中で抜けた）ところで配る
    if (!withAssets && this.isHost && !this.joining() && this.imagesPending()) withAssets = true;
    if (withAssets) {
      this.assetVersion++;
      this.readyAt = null; // 配り直したので、届き直してから猶予を数え直す
    }
    this.room = { ...this.host.snapshot(), swordsLoading: this.swordsLoading(),
      startsInMs: this.autoStartAt === null ? null : Math.max(0, this.autoStartAt - this.now()),
      countdownBegun: this.begunMatchId !== null && this.begunMatchId === this.host.matchId };
    // 部屋からいなくなった人の画像は、相手も名簿ごと手放している。同じ ID で戻ってきたら（NPC の入れ直しなど）配り直す
    for (const link of this.links.values())
      for (const playerId of link.sentImages.keys())
        if (!this.room.players.some(p => p.playerId === playerId)) link.sentImages.delete(playerId);
    if (withAssets) {
      for (const link of this.links.values())
        if (link.playerId) this.send(link, 'ROSTER', { room: this.rosterFor(link), assetVersion: this.assetVersion });
    } else this.broadcast('STATE', { room: withoutImages(this.room) });
    this.notify();
  }

  // ▼【修正】以前は誰かが入るたび・剣を変えるたびに、全員分の剣画像（1人あたり0.3〜1.2MB）を全員に配り直していた。
  // 細い回線では名簿1通が数MBになり、受け取りに数十秒かかって入室が時間切れになっていた。
  // その相手にまだ配っていない画像だけを載せ、ほかの人は画像を抜いて送る（受け取った側は手元の画像と重ねる）。
  // 相手自身の剣は本人が持っているので送らない。通信路は順番どおり届くので、配った画像はこの名簿より先に届いている。
  // 比べるのは1枚ずつなので、手持ちの中で装備を替えたときは、新しく装備した1枚だけを送る。
  // 入室の途中の人がいる間は、装備中の剣の画像だけを配る。その人のロビーが早く出るよう、回線を入室のやり取りに空けておく
  rosterFor(link) {
    const mainOnly = this.joining();
    return { ...this.room, players: this.room.players.map(p => {
      if (p.playerId === link.playerId) return { ...p, swordData: stripImages(p.swordData) };
      // 比べるのはホストが持っている剣そのもの。名簿は写し（文字列も別物）なので、名簿どうしで比べると毎回中身を読み比べることになる
      const sword = this.host.get(p.playerId)?.swordData ?? p.swordData;
      const known = link.sentImages.get(p.playerId);
      link.sentImages.set(p.playerId, imagesAfterSend(sword, known, mainOnly));
      return { ...p, swordData: imagesToSend(sword, known, mainOnly) };
    }) };
  }

  receive(link, message) {
    if (this.closed || this.links.get(link.conn.peer) !== link || !message || typeof message !== 'object') return;
    if (message.protocolVersion !== PROTOCOL_VERSION) {
      this.send(link, 'REJECT', { reason: 'ゲームのバージョンが異なります。再読み込みしてください。' });
      link.conn.close(); return;
    }
    // ▼【修正】生きているかどうかは通信路そのものの話なので、部屋の合言葉(roomEpoch)を確かめる前に記録する。
    // ゲストは入室の返事(ACCEPT)が来るまで合言葉を知らないため、以前はその間お互いの生存確認(PING)が捨てられ、数えられていなかった
    link.lastSeen = this.now();
    if (message.type !== 'JOIN' && message.type !== 'ACCEPT' && message.type !== 'REJECT' &&
        message.roomEpoch !== this.epoch) return;
    try {
      if (this.isHost) this.receiveAsHost(link, message);
      else this.receiveAsGuest(link, message);
    } catch (e) {
      this.error = e.message;
      if (!link.playerId && this.isHost) { this.send(link, 'REJECT', { reason: e.message }); link.conn.close(); }
      this.notify();
    }
  }

  receiveAsHost(link, m) {
    if (m.type === 'JOIN') {
      if (link.playerId) return;
      link.playerId = this.host.join(link.conn.peer, fillEquippedSlot(m.swordData, m.swordData));
      this.send(link, 'ACCEPT', { playerId: link.playerId });
      this.publish(true); return;
    }
    if (!link.playerId) return;
    switch (m.type) {
      case 'ROSTER_ACK':
        if (m.assetVersion === this.assetVersion) link.assetAck = m.assetVersion;
        // 古い版への返事でも、本人の画面にロビーが出たことに変わりはないので、到着として扱う
        if (this.host.markArrived(link.playerId)) this.publish();
        else this.notify();
        break;
      case 'READY':
        if (m.readyVersion === this.room.readyVersion && this.host.setReady(link.playerId, m.ready)) this.publish(); break;
      case 'SWORD':
        // ゲストはホストがまだ持っていない画像だけを送ってくる（sendSword）。持っている画像と重ねてから受け付ける
        this.host.updateSword(link.playerId,
          fillEquippedSlot(mergeSword(this.host.get(link.playerId)?.swordData, m.swordData), m.swordData));
        this.publish(true); break;
      case 'INITIALIZED': this.loaded(link.playerId, m.matchId); break;
      case 'INTRO_DONE': this.markIntroDone(link.playerId, m.matchId); break;
      case 'LOAD_FAILED':
        if (m.matchId === this.room.matchId && ACTIVE.includes(this.room.phase)) this.abort('ゲームの初期化に失敗しました。');
        break;
      case 'INPUT': {
        const input = this.host.acceptInput(link.conn.peer, m, this.now());
        if (input) this.command('ReceiveMultiplayerInput', input);
        break;
      }
      case 'DELAY':
        // ゲストが測った「表示が止まらないために必要な遅延」(秒)。ホストの Unity が全員の最大を共通の遅延にする。
        // 誰の値かはパケットの中身ではなく、送ってきた接続から決める
        if (link.playerId && m.matchId === this.room.matchId && ['COUNTDOWN', 'PLAYING'].includes(this.room.phase) &&
            Number.isFinite(m.delay) && m.delay >= 0 && m.delay <= 1)
          this.command('SetGuestDelay', { matchId: m.matchId, playerId: link.playerId, delay: m.delay });
        break;
      case 'RESULT_ACK':
        if (m.matchId === this.result?.matchId) link.resultAck = m.matchId; break;
      case 'RETURN':
        if (m.matchId === this.room.matchId && this.host.returnToLobby(link.playerId)) this.publish(); break;
      case 'LEAVE': this.disconnected(link); link.conn.close(); break;
      case 'SPIN':
        // 連打で全員の画面が回り続けないよう、同じ人からは回転1回分の間隔を空けて受ける。
        // 回せるのは自分の剣だけ。誰の剣かはパケットの中身ではなく、送ってきた接続から決める。
        if (this.now() - (link.lastSpin ?? -Infinity) < SPIN_INTERVAL || !this.markSpin(link.playerId)) break;
        link.lastSpin = this.now();
        // 送ってきた本人は自分の画面でもう回しているので、ほかの人にだけ配る。
        for (const other of this.links.values()) if (other !== link && other.playerId) this.send(other, 'SPIN', { playerId: link.playerId });
        this.notify(); break;
      case 'PING': this.send(link, 'PONG'); break;
      default: break; // Guests may not publish state, modes, sync or results.
    }
  }

  receiveAsGuest(link, m) {
    switch (m.type) {
      case 'ACCEPT':
        if (this.localPlayerId) return;
        this.epoch = m.roomEpoch; this.localPlayerId = m.playerId; link.playerId = 'p0'; break;
      case 'REJECT': this.error = m.reason; this.close(false); return;
      case 'ROSTER':
      case 'STATE': {
        if (!this.localPlayerId || !m.room || m.room.players?.length > MAX_PLAYERS ||
            (this.room && m.room.revision < this.room.revision)) return;
        const previous = this.room;
        // ROSTER は、まだ届いていない剣画像だけを載せてくる（RoomSession.rosterFor）。載っていない画像は手元のものと重ねる。
        // 自分の剣の画像はホストから送られてこないので、自分が持っている剣（最後に送ったもの）と重ねる
        this.room = { ...m.room, players: m.room.players.map(p => ({ ...p,
          swordData: fillEquippedSlot(mergeSword(p.playerId === this.localPlayerId ? this.sword
            : previous?.players.find(old => old.playerId === p.playerId)?.swordData, p.swordData), p.swordData) })) };
        if (m.type === 'ROSTER') {
          this.room.players.forEach(p => validateSword(p.swordData));
          this.send(link, 'ROSTER_ACK', { assetVersion: m.assetVersion });
          // ロビーに入れたので、入室のときに後回しにした手持ちの剣の画像を送る（2回目からは送るものが無ければ何もしない）
          this.sendSword(false);
        }
        this.settlePendingReady();
        break;
      }
      case 'PREPARE': {
        if (!this.room || m.matchId !== this.room.matchId || this.room.phase !== 'LOADING' || this.initializing === m.matchId) return;
        // PREPARE は剣画像を載せずに届く。画像は ROSTER で受け取り済みのものを重ねる。
        // ホストは全員が最新の ROSTER を受け取ったと確かめてから開始するので、ここで欠けることはないはずだが、
        // もし欠けていたら画像なしで始めず、読み込み失敗としてホストに開始を取り消してもらう。
        const config = this.withRosterImages(m);
        if (!config) {
          this.error = 'ゲームの初期化に失敗しました。';
          this.sendToHost('LOAD_FAILED', { matchId: m.matchId }); break;
        }
        this.initialize(config); break;
      }
      case 'SYNC':
        if (m.matchId !== this.room?.matchId || !['COUNTDOWN', 'PLAYING'].includes(this.room.phase) ||
            !Number.isSafeInteger(m.tick) || m.tick <= (this.sync?.tick ?? -1)) return;
        // 画面(React)は sync を使っていないので notify しない(30回/秒の再描画が Unity と同じスレッドを詰まらせる)
        this.sync = this.payload(m); this.command('SyncMultiplayer', this.sync); return;
      case 'RESULT':
        if (m.matchId !== this.room?.matchId || !['PLAYING', 'RESULT'].includes(this.room.phase)) return;
        if (!this.result) {
          this.resultPlayers = structuredClone(this.room.players);
          this.result = this.payload(m); this.command('FinishMultiplayer', this.result);
        }
        this.send(link, 'RESULT_ACK', { matchId: m.matchId }); break;
      case 'ABORT':
        if (m.matchId !== this.room?.matchId) return;
        this.error = m.reason; this.initializing = null; this.aborted = { matchId: m.matchId, reason: m.reason };
        this.command('StopMultiplayer', { matchId: m.matchId }); break;
      case 'SPIN': if (!this.markSpin(m.playerId)) return; break;
      case 'PING': this.send(link, 'PONG'); break;
      case 'PONG': this.recordRtt(link); return;
      case 'CLOSED': this.error = HOST_CLOSED_MESSAGE; this.close(false); return;
      default: break;
    }
    this.notify();
  }

  withRosterImages(config) {
    try {
      return { ...config, players: config.players.map(p => {
        const known = this.room.players.find(old => old.playerId === p.playerId);
        if (!known) throw new Error('missing player');
        const swordData = mergeSword(known.swordData, p.swordData);
        validateSword(swordData);
        // 後回しにした手持ちの剣が届いていなければ、欠けたまま始めない（ホストはそろうまで開始しないので、本来は起きない）
        if (missingSlotImages(swordData)) throw new Error('missing sword image');
        return { ...p, swordData };
      }) };
    } catch { return null; }
  }

  payload(message) {
    const data = { ...message };
    delete data.type; delete data.protocolVersion; delete data.roomEpoch;
    return data;
  }
  setReady(ready) {
    if (this.closed) return;
    if (this.isHost) { if (this.host.setReady('p0', ready)) this.publish(); }
    else {
      this.sendToHost('READY', { ready, readyVersion: this.room?.readyVersion });
      if (this.room) {
        this.pendingReady = { ready, readyVersion: this.room.readyVersion, until: this.now() + READY_PENDING_MS };
        this.notify();
      }
    }
  }
  // ロビーで自分の剣を回す。全員の画面で同じ剣が回る。回っている途中は重ねて回せない。
  spinSword() {
    if (this.closed || this.now() - (this.lastSpin ?? -Infinity) < SPIN_DURATION || !this.markSpin(this.localPlayerId)) return;
    this.lastSpin = this.now();
    if (this.isHost) this.broadcast('SPIN', { playerId: this.localPlayerId });
    else this.sendToHost('SPIN');
    this.notify();
  }
  markSpin(playerId) {
    if (this.room?.phase !== 'LOBBY' || typeof playerId !== 'string' ||
        !this.room.players.some(p => p.playerId === playerId)) return false;
    this.spins = { ...this.spins, [playerId]: (this.spins[playerId] ?? 0) + 1 };
    return true;
  }
  setGameMode(mode) { if (!this.closed && this.isHost) { this.host.setGameMode(mode); this.publish(); } }
  setLivesMode(enabled) { if (!this.closed && this.isHost) { this.host.setLivesMode(enabled); this.publish(); } }
  setSoloMode(enabled) { if (!this.closed && this.isHost) { this.host.setSoloMode(enabled); this.publish(); } }
  setBossPlayer(playerId) { if (!this.closed && this.isHost) { this.host.setBossPlayer(playerId); this.publish(); } }
  // NPC を入れたときは剣画像をゲストへ配り直す必要があるので ROSTER（publish(true)）で送る。
  // assetVersion が進むので、開始ボタンは assetsDelivered() が全員の受け取りを確かめるまで押せない。
  setNpcBoss(enabled) { if (!this.closed && this.isHost) { this.host.setNpcBoss(enabled); this.publish(true); } }
  updateSword(sword) {
    if (this.closed) return;
    this.sword = validateSword(sword);
    if (this.isHost) { this.host.updateSword('p0', this.sword); this.publish(true); }
    else this.sendSword(true);
  }
  // ゲスト：自分の剣をホストへ送る。
  // changed=false：入室のときに後回しにした手持ちの剣の画像だけを送る（ホストが持っていない分。無ければ送らない）。
  // changed=true：自分で剣を変えたとき。画像は全部送る（変更がちょうど開始と重なって断られても、次に変えたときに必ずそろうように）。
  // ほかの人へは、ホストがその相手にまだ配っていない画像だけを配る（rosterFor）
  sendSword(changed) {
    if (this.isHost || !this.hostHas) return;
    if (!changed && sameImages(imagesOf(this.sword), this.hostHas)) return;
    this.sendToHost('SWORD', { swordData: imagesToSend(this.sword, changed ? null : this.hostHas) });
    this.hostHas = imagesOf(this.sword);
  }
  sendToHost(type, data) { const link = this.links.values().next().value; if (link) this.send(link, type, data); }

  prepare() {
    if (!this.view().canStart) throw new Error('全員の準備と武器データの受信を待ってください。');
    this.host.prepare(); this.publish();
    const config = { matchId: this.room.matchId, gameMode: this.room.gameMode, livesMode: this.room.livesMode,
      soloMode: this.room.soloMode, soloBuff: this.room.soloMode ? { ...SOLO_BUFF } : null,
      players: this.assignRoles(this.room.players) };
    this.loadDeadline = this.now() + 60000;
    this.beginAt = this.now() + LOBBY_FADE_MS + MATCH_INTRO_MS; this.pendingBegin = null;
    this.introDone = new Set(); this.begunMatchId = null;
    // 剣画像は ROSTER で配り済み（canStart が全員の受け取りを確かめている）。開始時に数MBを送り直すと、
    // 回線の細い端末では後ろに詰まった PING が10秒以上届かず、切断扱いになっていた。
    this.broadcast('PREPARE', { ...config, players: config.players.map(p => ({ ...p, swordData: stripImages(p.swordData) })) });
    this.initialize(config);
  }

  // Fisher-Yates。乱数は注入されたものを使うので、テストから並びを固定できる。
  shuffle(items) {
    for (let i = items.length - 1; i > 0; i--) {
      const j = Math.floor(this.random() * (i + 1));
      [items[i], items[j]] = [items[j], items[i]];
    }
    return items;
  }

  // 陣営とスポーン位置を決めて PREPARE で全員に配る。
  // 1vs3 ではホストが指名したボスを spawnIndex 0 に固定し、トリオだけを残りの席で
  // シャッフルする。こうしないと陣営が入り混じった配置で試合が始まってしまう。
  assignRoles(players) {
    // 独楽モードでは柄の補正を外した値で戦う（swordForGameMode）
    // isNpc は Unity との取り決め。ホストの Unity だけが、これの立った剣に NPC の入力役（BossNpcBrain）を付ける。
    const describe = (player, team, spawnIndex) => ({ playerId: player.playerId,
      slotIndex: player.slotIndex, spawnIndex, team, isNpc: !!player.npc,
      swordData: swordForGameMode(player.swordData, this.room.gameMode) });
    if (!this.room.soloMode) {
      const spawnSlots = this.shuffle(players.map((_, i) => i));
      return players.map((player, i) => describe(player, 0, spawnSlots[i]));
    }
    // 指名が有効かどうかは canStart() が既に確かめているので、ここでは見つかる前提でよい
    const bossId = this.room.bossPlayerId;
    const trioSpawns = this.shuffle(Array.from({ length: players.length - 1 }, (_, i) => i + 1));
    let nextTrioSpawn = 0;
    return players.map(player => player.playerId === bossId
      ? describe(player, 0, 0)
      : describe(player, 1, trioSpawns[nextTrioSpawn++]));
  }

  initialize(config) {
    this.initializing = config.matchId;
    this.result = null; this.resultPlayers = []; this.sync = null; this.sequence = 0; this.error = '';
    this.pendingUltimate = null;
    this.command('InitializeMultiplayer', { ...config, localPlayerId: this.localPlayerId, isHost: this.isHost });
    this.notify();
  }

  loaded(playerId, matchId) {
    if (!this.host.markLoaded(playerId, matchId)) return;
    this.publish();
    if (this.room.phase === 'COUNTDOWN') {
      this.loadDeadline = Infinity;
      this.pendingBegin = matchId; this.beginIfDue();
    }
  }

  // 開始の演出を全員が見終えてから、Unity のカウントダウンを始める（演出の裏でカウントダウンが進まないように）。
  // 演出の時間は各自の画面で数えるので、読み込みで画面が重くなった人は遅れて終わる。その人も待つ。
  // ただし知らせが届かないまま止まらないよう、ホストの演出が終わってから INTRO_WAIT_LIMIT 過ぎたら始める
  beginIfDue() {
    if (this.pendingBegin === null || this.now() < this.beginAt) return;
    const watching = this.room.players.some(p => !p.npc && p.connected && !this.introDone.has(p.playerId));
    if (watching && this.now() < this.beginAt + INTRO_WAIT_LIMIT) return;
    const matchId = this.pendingBegin;
    this.pendingBegin = null;
    if (matchId === this.room?.matchId && this.room.phase === 'COUNTDOWN') {
      this.command('BeginMultiplayer', { matchId });
      this.begunMatchId = matchId; this.publish();
    }
  }

  // 自分の画面で開始の演出を見終えた（useMatchIntro から呼ぶ）。ゲストはホストに知らせる
  finishIntro(matchId) {
    if (this.closed || matchId !== this.room?.matchId || !['LOADING', 'COUNTDOWN'].includes(this.room.phase)) return;
    if (this.isHost) this.markIntroDone('p0', matchId);
    else this.sendToHost('INTRO_DONE', { matchId });
  }
  markIntroDone(playerId, matchId) {
    if (matchId !== this.room?.matchId || !['LOADING', 'COUNTDOWN'].includes(this.room.phase)) return;
    this.introDone.add(playerId); this.beginIfDue();
  }

  unityEvent(type, data) {
    if (this.closed || !data || data.matchId !== this.room?.matchId) return;
    if (type === 'INITIALIZED') {
      if (this.isHost) this.loaded('p0', data.matchId); else this.sendToHost('INITIALIZED', data);
    } else if (type === 'LOAD_FAILED') {
      if (this.isHost) this.abort('ゲームの初期化に失敗しました。'); else this.sendToHost('LOAD_FAILED', data);
    } else if (type === 'INPUT' && this.room.phase === 'PLAYING') {
      const isPrimary = data.action === 'PRIMARY' && ['LEFT', 'RIGHT'].includes(data.direction);
      // SUPPRESS はボスの制圧。撃てる条件はUnity側が判断するので、ここは中継するだけ。
      const isUltimate = data.action === 'ULTIMATE' || data.action === 'SUPPRESS';
      if (!isPrimary && !isUltimate) return;
      const input = isPrimary
        ? { matchId: data.matchId, seq: ++this.sequence, action: 'PRIMARY', direction: data.direction }
        : { matchId: data.matchId, seq: ++this.sequence, action: data.action };
      if (this.isHost) this.command('ReceiveMultiplayerInput', { ...input, playerId: 'p0' });
      else {
        this.sendToHost('INPUT', input);
        // 必殺技/制圧は発生頻度が低く見た目にも残り続けるため、電波が弱くこの1回が
        // 届かないと「SPは満タンなのにボタンが反応しない」まま固まって見える。
        // 届いていれば再送分はホスト側のseqチェックで無視されるだけなので安全。
        if (isUltimate) this.pendingUltimate = { input, attemptsLeft: 6 };
      }
    } else if (type === 'DELAY' && !this.isHost && ['COUNTDOWN', 'PLAYING'].includes(this.room.phase)) {
      this.sendToHost('DELAY', { matchId: data.matchId, delay: data.delay });
    } else if (this.isHost && type === 'PLAYING') {
      if (this.host.beginPlaying(data.matchId)) this.publish();
    } else if (this.isHost && type === 'SYNC' && ['COUNTDOWN', 'PLAYING'].includes(this.room.phase)) {
      if (!Number.isSafeInteger(data.tick) || data.tick <= (this.sync?.tick ?? -1)) return;
      // 画面(React)は sync を使っていないので、ここでは notify しない。30回/秒の再描画が Unity と同じスレッドを詰まらせ、ホストの画面がカクつく原因になる
      this.sync = data; this.broadcast('SYNC', data);
    } else if (this.isHost && type === 'RESULT' && this.host.finish(data.matchId)) {
      this.resultPlayers = structuredClone(this.room.players);
      this.result = data; this.publish(); this.broadcast('RESULT', data); this.notify();
    }
  }

  autoStartTick(now) {
    if (!this.isHost || !this.host.autoStart) return;
    if (this.room.phase !== 'LOBBY' || !this.host.canStart()) { this.cancelAutoStart(); return; }
    const full = this.room.players.length >= this.host.seatLimit;
    this.gatheredAt ??= now;
    if (full) this.fullAt ??= now; else this.fullAt = null;
    const deadline = full ? this.fullAt + AUTO_START_DELAY : this.gatheredAt + FILL_TIMEOUT;
    if (deadline !== this.autoStartAt) { this.autoStartAt = deadline; this.publish(); }
    // 武器データ(画像込み)が全員に届いてUnity側の読み込みが終わるまでは開始しない。
    // readyAtの管理はpump()側で手動の部屋(ホストがStartを押す形)と共通化してあり、
    // view().canStartが「届いてからASSETS_READY_DELAY経過したか」までまとめて見ている。
    const ready = this.view().canStart;
    // ▼【調査用】オートスタートが詰まる不具合の調査用ログ。
    // localStorage.setItem('POSE_SWORD_NET_DEBUG', '1') で有効化できる。
    try {
      if (localStorage.getItem('POSE_SWORD_NET_DEBUG') === '1') {
        console.log('[net] autoStartTick', { now, deadline, hitDeadline: now >= deadline, ready, readyAt: this.readyAt,
          hitReadyDelay: this.readyAt != null && now >= this.readyAt + ASSETS_READY_DELAY,
          players: this.room.players.length, seatLimit: this.host.seatLimit,
          links: [...this.links.values()].map(l => ({ playerId: l.playerId, assetAck: l.assetAck })),
          assetVersion: this.assetVersion });
      }
    } catch { /* ignore */ }
    if (now >= deadline && ready) { this.cancelAutoStart(); this.prepare(); }
  }

  cancelAutoStart() {
    // readyAtは手動の部屋とも共通のトラッカーなのでここでは触らない(pump()側で管理する)。
    this.gatheredAt = null; this.fullAt = null;
    if (this.autoStartAt === null) return;
    this.autoStartAt = null;
    if (this.room.phase === 'LOBBY') this.publish();
  }

  abort(reason) {
    const matchId = this.room.matchId;
    this.broadcast('ABORT', { matchId, reason });
    this.command('StopMultiplayer', { matchId });
    this.error = reason; this.initializing = null; this.loadDeadline = Infinity; this.aborted = { matchId, reason };
    this.pendingBegin = null;
    this.host.abort(); this.publish();
  }

  returnToLobby() {
    if (this.closed) return;
    if (this.isHost) { if (this.host.returnToLobby('p0')) this.publish(); }
    else this.sendToHost('RETURN', { matchId: this.room?.matchId });
  }

  disconnected(link) {
    if (this.links.get(link.conn.peer) !== link) return;
    this.links.delete(link.conn.peer);
    if (this.closed) return;
    if (this.isHost) {
      const change = this.host.removeConnection(link.conn.peer);
      if (change.kind === 'ABORT') this.abort('参加者との接続が切れたため、開始を取り消しました。');
      else {
        if (change.kind === 'FORFEIT') this.command('ForfeitMultiplayer', { matchId: this.room.matchId, playerId: change.playerId });
        this.publish();
      }
    } else {
      this.error ||= 'ホストとの接続が切れました。';
      this.close(false);
    }
  }

  // ゲスト：PING を送ってから PONG が返るまでの時間を記録し、直近10回の最小を Unity に渡す。
  // SYNC の後ろに並んで遅れた回に引っ張られないよう、最小を使う
  recordRtt(link) {
    if (link.pingAt == null) return;
    const rtt = this.now() - link.pingAt; link.pingAt = null;
    this.rtts = [...this.rtts.slice(-9), rtt];
    if (this.room?.matchId && ['COUNTDOWN', 'PLAYING'].includes(this.room.phase))
      this.command('SetNetworkRtt', { matchId: this.room.matchId, rtt: Math.min(...this.rtts) });
  }

  pump() {
    if (this.closed) return;
    const now = this.now();
    if (this.isHost) {
      if (this.assetsReady()) this.readyAt ??= now; else this.readyAt = null;
      // 手動の部屋はpublish()が呼ばれた瞬間にしかReact側のviewを更新しないため、これが
      // ないとASSETS_READY_DELAY経過後もStartボタンが押せないままになってしまう。
      // 剣の受け渡し待ちが始まった・終わったときは、ゲストにも知らせる
      if (this.room.phase === 'LOBBY') { if (this.swordsLoading() !== this.room.swordsLoading) this.publish(); else this.notify(); }
    }
    if (this.isHost && this.room.phase === 'LOADING' && now >= this.loadDeadline) this.abort('読み込みが時間内に完了しませんでした。');
    if (this.isHost) this.beginIfDue();
    for (const link of [...this.links.values()]) {
      // ▼【修正】以前は「つないでから10秒以内に入室が済まなければ切る」だったため、細い回線では
      // JOIN（剣画像入り）を送り終える前に切られていた。届き続けている間は待ち、上限は JOIN_LIMIT にする
      if (now - link.lastSeen >= SILENCE_LIMIT || (!link.playerId && now - link.attachedAt >= JOIN_LIMIT)) {
        this.disconnected(link); link.conn.close(); continue;
      }
      this.flushPendingSync(link);
      if (this.isHost && this.result && link.playerId && link.resultAck !== this.result.matchId && now - link.lastResult >= 1000) {
        this.send(link, 'RESULT', this.result); link.lastResult = now;
      }
      if (now - this.lastHeartbeat >= 1000) { if (!this.isHost) link.pingAt = now; this.send(link, 'PING'); }
    }
    if (now - this.lastHeartbeat >= 1000) this.lastHeartbeat = now;
    if (!this.isHost && this.pendingUltimate && this.room?.phase === 'PLAYING') {
      const link = this.links.values().next().value;
      if (link?.conn.open) {
        this.sendToHost('INPUT', this.pendingUltimate.input);
        if (--this.pendingUltimate.attemptsLeft <= 0) this.pendingUltimate = null;
      }
    } else if (this.pendingUltimate && this.room?.phase !== 'PLAYING') {
      this.pendingUltimate = null;
    }
    if (!this.isHost && this.pendingReady && now >= this.pendingReady.until) { this.pendingReady = null; this.notify(); }
    this.autoStartTick(now);
  }

  close(notifyPeers = true) {
    if (this.closed) return;
    this.closed = true;
    if (notifyPeers) {
      if (this.isHost) this.broadcast('CLOSED'); else this.sendToHost('LEAVE');
    }
    if (ACTIVE.includes(this.room?.phase)) this.command('StopMultiplayer', { matchId: this.room.matchId });
    for (const link of this.links.values()) link.conn.close();
    this.links.clear(); this.notify();
  }
}
