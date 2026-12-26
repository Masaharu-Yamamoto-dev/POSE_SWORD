import test from 'node:test';
import assert from 'node:assert/strict';
import { ASSETS_READY_DELAY, AUTO_START_DELAY, FILL_TIMEOUT, LOBBY_FADE_MS, MATCH_INTRO_MS, RoomSession, SYNC_BACKLOG_BYTES } from '../src/network/RoomSession.js';
import { PROTOCOL_VERSION } from '../src/network/HostRoom.js';
import { INTRO_WAIT_LIMIT, JOIN_LIMIT, READY_PENDING_MS, SILENCE_LIMIT } from '../src/network/RoomSession.js';

const sword = { name: '剣', hp: 100, attack: 50, weight: 50, imageStr: 'aGVsbG8=' };
// Queue messages like a DataChannel (never synchronously re-enter send()).
function network() {
  const queue = [];
  const link = (peer) => {
    const ends = [0, 1].map(() => ({ peer, open: true, bufferSize: 0, handlers: {}, sent: [],
      on(type, fn) { (this.handlers[type] ??= []).push(fn); },
      emit(type, value) { for (const fn of this.handlers[type] ?? []) fn(value); },
    }));
    ends.forEach((end, i) => {
      end.send = data => { end.sent.push(structuredClone(data)); queue.push(() => ends[1 - i].emit('data', structuredClone(data))); };
      end.close = () => { if (!end.open) return; ends.forEach(e => { e.open = false; }); queue.push(() => ends.forEach(e => e.emit('close'))); };
    });
    return ends;
  };
  return { link, flush() { let n = 0; while (queue.length) { if (++n > 10000) throw Error('message loop'); queue.shift()(); } } };
}

// swordFor(i)：i 番目（0 がホスト）の剣。省略すると全員同じ剣
function setup(hostOptions = {}, guestCount = 3, swordFor = () => sword) {
  const net = network();
  let now = 0;
  const commands = [[], [], [], []];
  const host = new RoomSession({ isHost: true, roomEpoch: 'epoch', sword: swordFor(0), now: () => now,
    onUnity: c => commands[0].push(c), ...hostOptions });
  const guests = [];
  const links = [];
  for (let i = 1; i <= guestCount; i++) {
    const guest = new RoomSession({ sword: swordFor(i), now: () => now, onUnity: c => commands[i].push(c) });
    const [a, b] = net.link(`peer-${i}`);
    host.attach(a); guest.attach(b);
    guests.push(guest); links.push([a, b]);
    net.flush();
  }
  return { host, guests, links, commands, net, advance(ms) { now += ms; } };
}

// 実時間を1秒ずつ進める。両側をpumpしないとハートビートが途切れて切断扱いになる。
function tick(s, seconds) {
  for (let i = 0; i < seconds; i++) {
    s.advance(1000);
    s.guests.forEach(g => g.pump()); s.net.flush();
    s.host.pump(); s.net.flush();
  }
}

// 手動の部屋も、武器データが届いてからASSETS_READY_DELAY分待たないとprepare()できない
// (ランダムマッチと同じ猶予。詳しくはRoomSession.jsのassetsBaseReady/readyAtを参照)。
function awaitReady(s) {
  s.host.pump(); s.advance(ASSETS_READY_DELAY); s.host.pump();
}

// 各自の画面で開始の演出を見終えた（useMatchIntro が finishIntro を呼ぶ）
function finishIntros(s, matchId, players = [s.host, ...s.guests]) {
  players.forEach(p => p.finishIntro(matchId)); s.net.flush();
}

function start(s) {
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const matchId = s.host.view().room.matchId;
  [s.host, ...s.guests].forEach(p => p.unityEvent('INITIALIZED', { matchId })); s.net.flush();
  s.host.unityEvent('PLAYING', { matchId }); s.net.flush();
  return matchId;
}

test('four sessions receive the same roster and wait for every Unity instance', () => {
  const s = setup();
  for (const guest of s.guests) assert.equal(guest.view().room.players.length, 4);
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
  s.host.prepare(); s.net.flush();
  const id = s.host.view().room.matchId;
  for (const p of [s.host, ...s.guests.slice(0, 2)]) p.unityEvent('INITIALIZED', { matchId: id });
  s.net.flush();
  assert.equal(s.host.view().room.phase, 'LOADING');
  s.guests[2].unityEvent('INITIALIZED', { matchId: id }); s.net.flush();
  assert.equal(s.host.view().room.phase, 'COUNTDOWN');
  // 全員そろっても、開始の演出を見せ終わるまではカウントダウンを始めない
  const begins = () => s.commands[0].filter(c => c.method === 'BeginMultiplayer').length;
  assert.equal(begins(), 0);
  finishIntros(s, id);
  s.advance(LOBBY_FADE_MS + MATCH_INTRO_MS - 1); s.host.pump();
  assert.equal(begins(), 0);
  s.advance(1); s.host.pump();
  assert.equal(begins(), 1);
  s.guests[2].unityEvent('INITIALIZED', { matchId: id }); s.net.flush(); s.host.pump();
  assert.equal(begins(), 1);
});

test('the countdown waits for a player whose intro finished late, and tells everyone when it begins', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const id = s.host.view().room.matchId;
  [s.host, ...s.guests].forEach(p => p.unityEvent('INITIALIZED', { matchId: id })); s.net.flush();
  const begins = () => s.commands[0].filter(c => c.method === 'BeginMultiplayer').length;
  // 3人目だけ、読み込みで画面が重く演出の終わりが遅れている
  s.advance(LOBBY_FADE_MS + MATCH_INTRO_MS);
  finishIntros(s, id, [s.host, ...s.guests.slice(0, 2)]); s.host.pump();
  assert.equal(begins(), 0);
  assert.equal(s.guests[0].view().room.countdownBegun, false);
  s.advance(1500);
  finishIntros(s, id, [s.guests[2]]);
  assert.equal(begins(), 1);
  for (const guest of s.guests) assert.equal(guest.view().room.countdownBegun, true);
});

test('a missing intro report holds the countdown only up to the limit', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const id = s.host.view().room.matchId;
  [s.host, ...s.guests].forEach(p => p.unityEvent('INITIALIZED', { matchId: id })); s.net.flush();
  finishIntros(s, id, [s.host, ...s.guests.slice(0, 2)]);
  const begins = () => s.commands[0].filter(c => c.method === 'BeginMultiplayer').length;
  // 10秒を超えるので、心拍を保つために1秒ずつ進める
  const wait = LOBBY_FADE_MS + MATCH_INTRO_MS + INTRO_WAIT_LIMIT;
  tick(s, Math.floor((wait - 1) / 1000));
  s.advance((wait - 1) % 1000); s.host.pump();
  assert.equal(begins(), 0);
  s.advance(1); s.host.pump();
  assert.equal(begins(), 1);
});

test('loading that outlasts the intro starts the countdown as soon as the last player loads', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const id = s.host.view().room.matchId;
  [s.host, ...s.guests.slice(0, 2)].forEach(p => p.unityEvent('INITIALIZED', { matchId: id })); s.net.flush();
  tick(s, Math.ceil((LOBBY_FADE_MS + MATCH_INTRO_MS) / 1000) + 1);
  finishIntros(s, id);
  assert.equal(s.commands[0].filter(c => c.method === 'BeginMultiplayer').length, 0);
  s.guests[2].unityEvent('INITIALIZED', { matchId: id }); s.net.flush();
  assert.equal(s.commands[0].filter(c => c.method === 'BeginMultiplayer').length, 1);
});

test('an aborted start never begins the countdown afterwards', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const id = s.host.view().room.matchId;
  [s.host, ...s.guests].forEach(p => p.unityEvent('INITIALIZED', { matchId: id })); s.net.flush();
  s.host.abort('テスト');
  s.advance(LOBBY_FADE_MS + MATCH_INTRO_MS); s.host.pump();
  assert.equal(s.commands[0].filter(c => c.method === 'BeginMultiplayer').length, 0);
});

test('guest input goes once to its own sword on the host; guest sync is ignored', () => {
  const s = setup(); const matchId = start(s);
  const guest = s.guests[1];
  guest.unityEvent('INPUT', { matchId, action: 'PRIMARY', direction: 'LEFT', playerId: 'p0' }); s.net.flush();
  const input = s.commands[0].filter(c => c.method === 'ReceiveMultiplayerInput').at(-1).data;
  assert.equal(input.playerId, guest.view().localPlayerId);
  assert.equal(input.direction, 'LEFT');
  const before = s.commands[0].length;
  s.links[1][1].send({ type: 'SYNC', protocolVersion: PROTOCOL_VERSION, roomEpoch: 'epoch', matchId, tick: 999 }); s.net.flush();
  assert.equal(s.commands[0].length, before);
});

test('only host results end the match, are acknowledged, and survive a host disconnect', () => {
  const s = setup(); const matchId = start(s);
  const result = { matchId, draw: false, winnerId: 'p2', standings: [] };
  s.host.unityEvent('RESULT', result); s.net.flush();
  assert.deepEqual(s.guests[0].view().result, result);
  const sends = s.links[0][0].sent.filter(m => m.type === 'RESULT').length;
  s.advance(2000); s.host.pump(); s.net.flush();
  assert.equal(s.links[0][0].sent.filter(m => m.type === 'RESULT').length, sends);
  s.links[0][0].close(); s.net.flush();
  assert.deepEqual(s.guests[0].view().result, result);
  assert.equal(s.guests[0].view().closed, true);
});

test('loading timeout cancels all clients; next match ignores old initialization', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const oldId = s.host.view().room.matchId;
  // Keep transports healthy while Unity fails to initialize.
  for (let i = 0; i < 61; i++) { s.advance(1000); s.guests.forEach(g => g.pump()); s.net.flush(); s.host.pump(); s.net.flush(); }
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(s.guests[0].view().room.phase, 'LOBBY');
  assert.equal(s.commands[1].filter(c => c.method === 'StopMultiplayer').length, 1);
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  s.guests[0].unityEvent('INITIALIZED', { matchId: oldId }); s.net.flush();
  assert.equal(s.host.view().room.players.find(p => p.playerId === s.guests[0].view().localPlayerId).loaded, false);
});

test('playing disconnect forfeits only that player and blocks replacement join', () => {
  const s = setup(); const matchId = start(s);
  s.links[0][0].close(); s.net.flush();
  assert.equal(s.host.view().room.phase, 'PLAYING');
  assert.deepEqual(s.commands[0].at(-1), { method: 'ForfeitMultiplayer', data: { matchId, playerId: s.guests[0].view().localPlayerId } });
  const [a, b] = s.net.link('late');
  const late = new RoomSession({ sword }); s.host.attach(a); late.attach(b); s.net.flush();
  assert.equal(late.view().closed, true);
});

test('snapshots exclude images and stale ticks, rematches reinitialize all participants', () => {
  const s = setup(); const matchId = start(s);
  s.host.unityEvent('SYNC', { matchId, tick: 10, players: [{ playerId: 'p0', hp: 100 }] }); s.net.flush();
  s.host.unityEvent('SYNC', { matchId, tick: 9, players: [] }); s.net.flush();
  assert.equal(s.guests[0].view().sync.tick, 10);
  assert.ok(s.links[0][0].sent.filter(m => m.type === 'STATE').every(m => !JSON.stringify(m).includes('imageStr')));
  s.host.unityEvent('RESULT', { matchId, standings: [], winnerId: 'p0' }); s.net.flush();
  [s.host, ...s.guests].forEach(p => p.returnToLobby()); s.net.flush();
  const nextId = start(s);
  assert.notEqual(nextId, matchId);
  assert.equal(s.guests[0].view().result, null);
});

test('protocol mismatch and a silent handshake release their reserved seats', () => {
  const s = setup();
  s.links[0][0].close(); s.net.flush();
  const [a, b] = s.net.link('old'); s.host.attach(a);
  b.send({ type: 'JOIN', protocolVersion: 1, swordData: sword }); s.net.flush();
  assert.equal(a.open, false);
  const [c] = s.net.link('silent'); s.host.attach(c);
  s.advance(11000); s.host.pump(); s.net.flush();
  assert.equal(c.open, false);
});

test('host cannot start until every guest acknowledges the latest weapon roster', () => {
  const s = setup();
  const send = s.links[2][1].send;
  s.links[2][1].send = m => { if (m.type !== 'ROSTER_ACK') send(m); };
  s.host.publish(true); s.net.flush();
  s.host.setReady(true);
  s.guests.forEach(g => g.setReady(true));
  s.net.flush();
  assert.equal(s.host.view().canStart, false);
  assert.throws(() => s.host.prepare());
});

test('unacknowledged results are resent; duplicate results do not replay finish', () => {
  const s = setup(); const matchId = start(s);
  const send = s.links[0][1].send;
  s.links[0][1].send = m => { if (m.type !== 'RESULT_ACK') send(m); };
  s.host.unityEvent('RESULT', { matchId, standings: [], winnerId: 'p0' }); s.net.flush();
  s.advance(1500); s.host.pump(); s.net.flush();
  assert.equal(s.links[0][0].sent.filter(m => m.type === 'RESULT').length, 2);
  assert.equal(s.commands[1].filter(c => c.method === 'FinishMultiplayer').length, 1);
});

test('a backed-up data channel gets only the latest sync, sent as soon as it drains', () => {
  const s = setup(); const matchId = start(s);
  const listeners = [];
  const channel = { bufferedAmount: SYNC_BACKLOG_BYTES + 1, addEventListener: (type, fn) => { if (type === 'bufferedamountlow') listeners.push(fn); } };
  s.links[0][0].dataChannel = channel;
  for (const tick of [1, 2, 3]) s.host.unityEvent('SYNC', { matchId, tick, players: [] });
  s.net.flush();
  assert.equal(s.guests[0].view().sync, null);
  assert.equal(listeners.length, 1);
  assert.equal(channel.bufferedAmountLowThreshold, SYNC_BACKLOG_BYTES);
  channel.bufferedAmount = 0;
  listeners.forEach(fn => fn()); s.net.flush();
  assert.equal(s.guests[0].view().sync.tick, 3);
  // ほかのゲストは詰まっていないので、すべて受け取っている
  assert.equal(s.guests[1].view().sync.tick, 3);
});

test('backpressure replaces unsent sync with latest and discards it on result', () => {
  const s = setup(); const matchId = start(s);
  s.links[0][0].bufferSize = 1;
  for (const tick of [1, 2, 3]) s.host.unityEvent('SYNC', { matchId, tick, players: [] });
  s.net.flush();
  assert.equal(s.guests[0].view().sync, null);
  s.links[0][0].bufferSize = 0;
  s.host.pump(); s.net.flush();
  assert.equal(s.guests[0].view().sync.tick, 3);
  s.links[0][0].bufferSize = 1;
  s.host.unityEvent('SYNC', { matchId, tick: 4, players: [] });
  s.host.unityEvent('RESULT', { matchId, standings: [], winnerId: 'p0' }); s.net.flush();
  s.links[0][0].bufferSize = 0;
  s.host.pump(); s.net.flush();
  assert.equal(s.guests[0].view().sync.tick, 3);
});

test('an initialization failure cancels every participant before play', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  s.guests[1].unityEvent('LOAD_FAILED', { matchId: s.host.view().room.matchId }); s.net.flush();
  assert.equal(s.host.view().room.phase, 'LOBBY');
  for (const guest of s.guests) assert.equal(guest.view().room.phase, 'LOBBY');
});

test('a ready message sent just before a mode change still counts', () => {
  const s = setup();
  s.guests[0].setReady(true); // Queued before the host changes the rule.
  s.host.setGameMode('1');
  s.net.flush();
  const playerId = s.guests[0].view().localPlayerId;
  // ルール変更では準備完了を解除しないので、行き違いになった準備完了もそのまま通る。
  assert.equal(s.host.view().room.players.find(p => p.playerId === playerId).ready, true);
});

test('two players use the shared initialization barrier, spawns and rematch', () => {
  const s = setup();
  s.links[0][0].close(); s.links[1][0].close(); s.net.flush();
  s.guests = [s.guests[2]];
  assert.equal(s.guests[0].view().room.players.length, 2);
  const first = start(s);
  const config = s.commands[0].find(c => c.method === 'InitializeMultiplayer').data;
  assert.deepEqual(config.players.map(p => p.slotIndex), [0, 1]);
  assert.deepEqual(config.players.map(p => p.spawnIndex).sort(), [0, 1]);
  s.host.unityEvent('RESULT', { matchId: first, winnerId: 'p3', standings: [] }); s.net.flush();
  [s.host, ...s.guests].forEach(p => p.returnToLobby()); s.net.flush();
  assert.notEqual(start(s), first);
});

test('three players start with three spawns and three arena slots', () => {
  const s = setup();
  s.links[1][0].close(); s.net.flush();
  s.guests = [s.guests[0], s.guests[2]];
  assert.equal(s.host.view().room.players.length, 3);
  start(s);
  const config = s.commands[0].find(c => c.method === 'InitializeMultiplayer').data;
  assert.equal(config.players.length, 3);
  assert.deepEqual(config.players.map(p => p.slotIndex), [0, 1, 2]);
  assert.deepEqual(config.players.map(p => p.spawnIndex).sort(), [0, 1, 2]);
});

test('a weapon change reaches the host, keeps that player ready and waits until everyone has it', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
  const other = { name: '別の剣', hp: 200, attack: 10, weight: 20, imageStr: 'd29ybGQ=' };
  s.guests[0].updateSword(other); s.net.flush();
  const playerId = s.guests[0].view().localPlayerId;
  const roster = s.host.view().room.players;
  assert.equal(roster.find(p => p.playerId === playerId).swordData.name, '別の剣');
  assert.equal(roster.find(p => p.playerId === playerId).ready, true, 'A weapon change does not clear readiness.');
  assert.equal(s.guests[1].view().room.players.find(p => p.playerId === playerId).swordData.imageStr, other.imageStr);
  // 配り直したので、全員に届いてから猶予を待ち直す
  assert.equal(s.host.view().canStart, false);
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
});

test('an auto-start room begins on its own once every seat is taken', () => {
  const s = setup({ seatLimit: 2, autoStart: true }, 1);
  assert.equal(s.host.view().room.players.length, 2);
  s.host.pump(); s.net.flush();
  // 待ち時間は RoomSession の定数をそのまま見る（値を調整してもテストを書き直さずに済むように）。
  assert.equal(s.host.view().room.startsInMs, AUTO_START_DELAY);
  assert.equal(s.guests[0].view().room.startsInMs, AUTO_START_DELAY);
  tick(s, AUTO_START_DELAY / 1000 - 1);
  assert.equal(s.host.view().room.phase, 'LOBBY');
  tick(s, 1);
  assert.equal(s.host.view().room.phase, 'LOADING');
  assert.equal(s.guests[0].view().room.phase, 'LOADING');
});

test('a four-seat auto room waits for the fill timeout, then starts short-handed', () => {
  const s = setup({ autoStart: true }, 1);
  s.host.pump(); s.net.flush();
  assert.equal(s.host.view().room.startsInMs, FILL_TIMEOUT);
  tick(s, FILL_TIMEOUT / 1000 - 1);
  assert.equal(s.host.view().room.phase, 'LOBBY');
  tick(s, 1);
  assert.equal(s.host.view().room.phase, 'LOADING');
  assert.equal(s.host.view().room.players.length, 2);
});

test('losing a player cancels the imminent start and waits again', () => {
  const s = setup({ autoStart: true }, 3);
  s.host.pump(); s.net.flush();
  assert.equal(s.host.view().room.startsInMs, AUTO_START_DELAY);
  s.links[0][0].close(); s.net.flush();
  s.host.pump(); s.net.flush();
  assert.equal(s.host.view().room.startsInMs, FILL_TIMEOUT);
  tick(s, AUTO_START_DELAY / 1000);
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(s.host.view().room.players.length, 3);
});

test('an auto-start room falling below two players stops counting down', () => {
  const s = setup({ seatLimit: 2, autoStart: true }, 1);
  s.host.pump(); s.net.flush();
  assert.equal(s.host.view().room.startsInMs, AUTO_START_DELAY);
  s.links[0][0].close(); s.net.flush();
  s.host.pump(); s.net.flush();
  assert.equal(s.host.view().room.startsInMs, null);
  tick(s, 5);
  assert.equal(s.host.view().room.phase, 'LOBBY');
});

test('a manual room never starts by itself', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
  tick(s, 70);
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(s.host.view().room.startsInMs, null);
});

test('packets queued on a disconnected transport cannot abort the surviving match', () => {
  const s = setup(); const matchId = start(s);
  s.links[0][1].send({ type: 'LOAD_FAILED', protocolVersion: PROTOCOL_VERSION, roomEpoch: 'epoch', matchId });
  s.host.disconnected(s.host.links.get('peer-1'));
  s.net.flush();
  assert.equal(s.host.view().room.phase, 'PLAYING');
  assert.equal(s.commands[0].filter(c => c.method === 'StopMultiplayer').length, 0);
});

test('result identities and images survive a player leaving the room', () => {
  const s = setup(); const matchId = start(s);
  const result = { matchId, winnerId: 'p0', standings: [] };
  s.host.unityEvent('RESULT', result); s.net.flush();
  s.links[0][0].close(); s.net.flush();
  for (const session of [s.host, s.guests[1]]) {
    assert.equal(session.view().room.players.some(p => p.playerId === 'p1'), false);
    assert.equal(session.view().resultPlayers.find(p => p.playerId === 'p1').swordData.imageStr, sword.imageStr);
  }
});

test('heartbeat traffic cannot hold an uncompleted handshake seat forever', () => {
  const s = setup(); s.links[0][0].close(); s.net.flush();
  const [a, b] = s.net.link('never-joins'); s.host.attach(a);
  const beat = seconds => {
    for (let i = 0; i < seconds; i++) {
      s.advance(1000);
      b.send({ type: 'PONG', protocolVersion: PROTOCOL_VERSION, roomEpoch: 'epoch' });
      s.guests.slice(1).forEach(g => g.pump()); s.net.flush(); s.host.pump(); s.net.flush();
    }
  };
  // 届き続けている間は、細い回線の入室を待つ（以前は10秒で切っていた）
  beat(SILENCE_LIMIT / 1000 + 2);
  assert.equal(a.open, true);
  // それでも入室の上限を過ぎたら切って、席を空ける
  beat((JOIN_LIMIT - SILENCE_LIMIT) / 1000);
  assert.equal(a.open, false);
  assert.equal(s.host.host.reserve('replacement'), true);
});

// 大きなメッセージは PeerJS が約16KBずつに切って送り、全部届くまで 'data' にならない。
// 細い回線で数十秒かかる名簿(ROSTER)を受け取っている間に、生存確認が後ろに並んで届かなくても切らない
test('a large message still arriving keeps the connection alive', () => {
  const s = setup({}, 2);
  const guest = new RoomSession({ sword, now: () => s.host.now() });
  const [a, b] = s.net.link('slow-download');
  a.dataChannel = new EventTarget(); b.dataChannel = new EventTarget();
  s.host.attach(a); guest.attach(b); s.net.flush();
  assert.ok(guest.view().room, 'The guest is in the room.');

  // ホストからの完成したメッセージは届かず、切れ端だけが届き続ける
  for (let i = 0; i < 20; i++) {
    s.advance(1000);
    b.dataChannel.dispatchEvent(new Event('message'));
    guest.pump();
  }
  assert.equal(guest.view().closed, false, 'Arriving pieces keep the host alive.');

  // 切れ端も止まったら、今までどおり切れる
  for (let i = 0; i < SILENCE_LIMIT / 1000; i++) { s.advance(1000); guest.pump(); }
  assert.equal(guest.view().closed, true);
  assert.equal(guest.view().error, 'ホストとの接続が切れました。');
});

// ゲストは入室の返事(ACCEPT)が来るまで部屋の合言葉を知らない。その間もお互いの生存確認を数え、
// 剣画像入りの JOIN を細い回線で送り終えるまで待つ（以前はつないでから10秒で両側が切っていた）
test('heartbeats count while a slow join is still on its way', () => {
  const s = setup({}, 2);
  const guest = new RoomSession({ sword, now: () => s.host.now() });
  const [a, b] = s.net.link('slow-upload');
  const held = []; const send = b.send;
  b.send = data => (data.type === 'JOIN' ? held.push(data) : send(data));
  s.host.attach(a); guest.attach(b); s.net.flush();
  assert.equal(held.length, 1, 'The JOIN is still on its way.');

  for (let i = 0; i < 15; i++) {
    s.advance(1000);
    guest.pump(); s.net.flush();
    s.host.pump(); s.guests.forEach(g => g.pump()); s.net.flush();
  }
  assert.equal(a.open, true, 'The host keeps the slow guest.');
  assert.equal(guest.view().closed, false, 'The slow guest keeps the host.');

  send(held.shift()); s.net.flush();
  assert.ok(guest.view().room, 'The slow guest gets in once its JOIN arrives.');
});

// ===== 1vs3（ボス vs 三人組） =====

function soloConfig(s) {
  return s.commands[0].find(c => c.method === 'InitializeMultiplayer').data;
}

// 1vs3 のボスは既定でホスト。ほかの人をボスにするテストのために指名し直す
function startSolo(s, bossId = 'p0') {
  s.host.setBossPlayer(bossId); s.net.flush();
  return start(s);
}

test('the named boss is handed to every client as the same roster', () => {
  const s = setup({ soloMode: true });
  startSolo(s, 'p2');
  const config = soloConfig(s);
  assert.equal(config.soloMode, true);
  assert.equal(config.players.find(p => p.team === 0).playerId, 'p2');
  assert.equal(config.players.filter(p => p.team === 0).length, 1);
  assert.equal(config.players.filter(p => p.team === 1).length, 3);
  // ゲストは自分で抽選せず、配られた結果をそのまま使う
  for (const guest of s.guests) {
    const mine = guest.view().room;
    assert.equal(mine.soloMode, true);
  }
  for (let i = 1; i <= 3; i++) {
    const guestConfig = s.commands[i].find(c => c.method === 'InitializeMultiplayer').data;
    assert.deepEqual(guestConfig.players.map(p => [p.playerId, p.team, p.spawnIndex]),
      config.players.map(p => [p.playerId, p.team, p.spawnIndex]));
  }
});

test('any seat may be named boss, including the host', () => {
  for (const expected of ['p0', 'p1', 'p2', 'p3']) {
    const s = setup({ soloMode: true });
    startSolo(s, expected);
    const boss = soloConfig(s).players.find(p => p.team === 0);
    assert.equal(boss.playerId, expected);
    assert.equal(soloConfig(s).players.filter(p => p.team === 1).length, 3);
  }
});

test('a solo room can be prepared without naming anyone: the host is the boss', () => {
  const s = setup({ soloMode: true });
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  assert.equal(s.host.view().room.bossPlayerId, 'p0');
  awaitReady(s); // 武器データが届いてからの猶予（main で手動の部屋にも入った）を待つ
  assert.equal(s.host.view().canStart, true);
  s.host.prepare(); s.net.flush();
  assert.equal(soloConfig(s).players.find(p => p.team === 0).playerId, 'p0');
});

test('the boss spawns apart from the trio and every seat is used once', () => {
  const s = setup({ soloMode: true });
  startSolo(s, 'p2');
  const config = soloConfig(s);
  assert.equal(config.players.find(p => p.team === 0).spawnIndex, 0);
  assert.deepEqual(config.players.filter(p => p.team === 1).map(p => p.spawnIndex).sort(), [1, 2, 3]);
  assert.deepEqual(config.players.map(p => p.spawnIndex).sort(), [0, 1, 2, 3]);
});

test('the boss buff rides along with the solo roster and is absent otherwise', () => {
  const solo = setup({ soloMode: true });
  startSolo(solo);
  const buff = soloConfig(solo).soloBuff;
  assert.equal(buff.maxSp, 200);
  assert.ok(buff.hpMultiplier > 1 && buff.suppressRadius > 0);
  for (const key of ['spinDash', 'giantSpin', 'clone', 'shieldReflect'])
    assert.ok(buff.bossSkill[key] > 0, `ボスの柄の必殺技の倍率（${key}）も配る`);

  const normal = setup();
  start(normal);
  const plain = soloConfig(normal);
  assert.equal(plain.soloMode, false);
  assert.equal(plain.soloBuff, null);
  assert.ok(plain.players.every(p => p.team === 0), '個人戦では陣営を分けない');
});

test('a rematch keeps the named boss unless the host changes it', () => {
  const s = setup({ soloMode: true });
  const matchId = startSolo(s, 'p1');
  assert.equal(soloConfig(s).players.find(p => p.team === 0).playerId, 'p1');
  s.host.unityEvent('RESULT', { matchId, winnerId: 'p1', draw: false, standings: [] }); s.net.flush();
  s.host.returnToLobby(); s.guests.forEach(g => g.returnToLobby()); s.net.flush();
  start(s);
  const configs = s.commands[0].filter(c => c.method === 'InitializeMultiplayer');
  assert.equal(configs.at(-1).data.players.find(p => p.team === 0).playerId, 'p1', '指名は再戦でも保たれる');
});

// ===== 1vs3 の NPC ボス（人間3人 vs NPC） =====

// ホスト＋ゲスト2人の 1vs3 の部屋に NPC ボスを入れる。NPC が空いた4席目を使う。
function setupNpcBoss() {
  const s = setup({ soloMode: true }, 2);
  s.host.setNpcBoss(true); s.net.flush();
  return s;
}

test('the NPC boss is handed to Unity as team 0 at spawn 0, flagged isNpc', () => {
  const s = setupNpcBoss();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const config = soloConfig(s);
  const npc = config.players.find(p => p.playerId === 'npc');
  assert.deepEqual([npc.team, npc.spawnIndex, npc.isNpc], [0, 0, true]);
  const humans = config.players.filter(p => p.playerId !== 'npc');
  assert.equal(humans.length, 3);
  assert.ok(humans.every(p => p.team === 1 && p.isNpc === false), '人間は全員トリオ側で、NPC ではない');
  assert.deepEqual(humans.map(p => p.spawnIndex).sort(), [1, 2, 3]);
  // ゲストの Unity にも同じ isNpc が届く（NPC の入力はホストの Unity だけが作るので、ゲストは見分けるだけ）
  for (let i = 1; i <= 2; i++) {
    const guestConfig = s.commands[i].find(c => c.method === 'InitializeMultiplayer').data;
    assert.deepEqual(guestConfig.players.map(p => [p.playerId, p.team, p.spawnIndex, p.isNpc]),
      config.players.map(p => [p.playerId, p.team, p.spawnIndex, p.isNpc]));
  }
});

test('an ordinary match marks every player as not an NPC', () => {
  const s = setup();
  start(s);
  assert.ok(soloConfig(s).players.every(p => p.isNpc === false));
});

test('turning on the NPC boss re-sends the roster so guests receive its sword image', () => {
  const s = setup({ soloMode: true }, 2);
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  const before = s.host.assetVersion;
  const rosters = () => s.links.map(([hostEnd]) => hostEnd.sent.filter(m => m.type === 'ROSTER').length);
  const sentBefore = rosters();
  s.host.setNpcBoss(true);
  assert.equal(s.host.assetVersion, before + 1);
  assert.deepEqual(rosters(), sentBefore.map(n => n + 1));
  // ゲストが受け取りを返すまでは開始できない（NPC の剣画像が届く前に始めない）
  awaitReady(s);
  assert.equal(s.host.view().canStart, false);
  s.net.flush();
  for (const guest of s.guests) {
    const room = guest.view().room;
    assert.equal(room.npcBoss, true);
    assert.equal(room.bossPlayerId, 'npc');
    const npc = room.players.find(p => p.playerId === 'npc');
    assert.ok(npc?.npc && npc.ready, 'NPC は最初から準備完了で名簿に載る');
    assert.ok(npc.swordData.imageStr, 'NPC の剣画像も ROSTER で届いている');
  }
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
});

test('an NPC boss room starts once the three humans are ready and the two guests load', () => {
  const s = setupNpcBoss();
  assert.equal(s.host.view().room.players.length, 4);
  s.host.setReady(true); s.guests[0].setReady(true); s.net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, false, '人間が1人でも準備中なら開始できない');
  s.guests[1].setReady(true); s.net.flush();
  assert.equal(s.host.view().canStart, true);
  s.host.prepare(); s.net.flush();
  const matchId = s.host.view().room.matchId;
  // NPC は INITIALIZED を送らない。人間3人の読み込みだけでカウントダウンに入る
  s.host.unityEvent('INITIALIZED', { matchId }); s.guests[0].unityEvent('INITIALIZED', { matchId }); s.net.flush();
  assert.equal(s.host.view().room.phase, 'LOADING');
  s.guests[1].unityEvent('INITIALIZED', { matchId }); s.net.flush();
  assert.equal(s.host.view().room.phase, 'COUNTDOWN');
  // NPC は演出も見ないので、人間3人が見終えればよい
  finishIntros(s, matchId);
  s.advance(LOBBY_FADE_MS + MATCH_INTRO_MS); s.host.pump();
  assert.equal(s.commands[0].filter(c => c.method === 'BeginMultiplayer').length, 1);
});

test('a suppress input reaches the host as its own action', () => {
  const s = setup({ soloMode: true });
  const matchId = startSolo(s);
  s.commands[0].length = 0;
  s.guests[0].unityEvent('INPUT', { matchId, action: 'SUPPRESS' }); s.net.flush();
  const relayed = s.commands[0].filter(c => c.method === 'ReceiveMultiplayerInput').map(c => c.data);
  assert.equal(relayed.length, 1);
  assert.equal(relayed[0].action, 'SUPPRESS');
  assert.equal(relayed[0].playerId, 'p1');
  assert.equal(relayed[0].direction, undefined);
});

test('the host applies its own suppress input without a round trip', () => {
  const s = setup({ soloMode: true });
  const matchId = startSolo(s);
  s.commands[0].length = 0;
  s.host.unityEvent('INPUT', { matchId, action: 'SUPPRESS' }); s.net.flush();
  const applied = s.commands[0].filter(c => c.method === 'ReceiveMultiplayerInput').map(c => c.data);
  assert.equal(applied.length, 1);
  assert.equal(applied[0].action, 'SUPPRESS');
  assert.equal(applied[0].playerId, 'p0');
});

test('unknown input actions are still discarded after adding suppress', () => {
  const s = setup({ soloMode: true });
  const matchId = startSolo(s);
  s.commands[0].length = 0;
  s.guests[0].unityEvent('INPUT', { matchId, action: 'STUN' }); s.net.flush();
  s.guests[0].unityEvent('INPUT', { matchId, action: 'PRIMARY', direction: 'UP' }); s.net.flush();
  assert.equal(s.commands[0].filter(c => c.method === 'ReceiveMultiplayerInput').length, 0);
});

test('spinning your own sword in the lobby reaches every screen once and is ignored outside the lobby', () => {
  const s = setup();
  const spins = session => session.view().spins;
  const g0 = s.guests[0].view().localPlayerId;
  // ゲストが自分の剣を回す：本人はすぐ、ホストとほかのゲストは合図を受けて1回ずつ回る。
  s.guests[0].spinSword();
  assert.equal(spins(s.guests[0])[g0], 1);
  s.net.flush();
  assert.equal(spins(s.host)[g0], 1);
  assert.equal(spins(s.guests[1])[g0], 1);
  assert.equal(spins(s.guests[0])[g0], 1, '回した本人に合図が戻って二重に回らない');
  // 回っている途中の連打は、自分の画面でも重ねて回らない。
  s.guests[0].spinSword(); s.net.flush();
  assert.equal(spins(s.guests[0])[g0], 1);
  assert.equal(spins(s.host)[g0], 1);
  s.advance(1000);
  s.guests[0].spinSword(); s.net.flush();
  assert.equal(spins(s.guests[0])[g0], 2);
  assert.equal(spins(s.host)[g0], 2);
  // 回るのは送ってきた本人の剣だけ。パケットで他人を名指ししても、その人の剣は回らない。
  s.advance(1000);
  s.guests[0].sendToHost('SPIN', { playerId: 'p0' }); s.net.flush();
  assert.equal(spins(s.host).p0, undefined);
  assert.equal(spins(s.host)[g0], 3);
  // ホストが回した分は全員に届く。
  s.host.spinSword(); s.net.flush();
  for (const guest of s.guests) assert.equal(spins(guest).p0, 1);
  // 対戦が始まったら回せない。
  s.advance(1000);
  start(s);
  s.host.spinSword(); s.net.flush();
  assert.equal(spins(s.guests[1]).p0, 1);
});

test('once the weapon data has settled, the last ready press makes the room startable at once', () => {
  const s = setup();
  // 武器データが届いてからの猶予は、準備完了を待っているあいだに過ぎる。
  awaitReady(s);
  assert.equal(s.host.view().canStart, false, '準備完了がそろうまでは開始できない');
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  assert.equal(s.host.view().canStart, true, '最後の1人が準備完了にした瞬間に開始できる');
  // 武器を変えて配り直したら、届き直してからもう一度猶予を待つ。
  s.guests[0].updateSword({ ...sword, name: '別の剣' }); s.net.flush();
  s.guests[0].setReady(true); s.net.flush();
  s.host.pump();
  assert.equal(s.host.view().canStart, false);
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
});

test('a player back in the lobby can ready up while others are still on the result screen', () => {
  const s = setup(); const matchId = start(s);
  const scores = s.host.view().room.players.map((p, i) => ({ playerId: p.playerId, rank: i + 1, damageDealt: 0, damageTaken: 0, kills: 0 }));
  s.host.unityEvent('RESULT', { matchId, scores, winnerPlayerId: 'p0' }); s.net.flush();
  assert.equal(s.host.view().room.phase, 'RESULT');
  // ホストとゲスト1人だけ先にロビーへ戻る。残りは結果画面のまま。
  s.host.returnToLobby(); s.guests[0].returnToLobby(); s.net.flush();
  assert.equal(s.host.view().room.phase, 'RESULT');
  s.host.setReady(true); s.guests[0].setReady(true); s.net.flush();
  const g0 = s.guests[0].view().localPlayerId;
  const ready = id => s.host.view().room.players.find(p => p.playerId === id).ready;
  assert.equal(ready('p0'), true);
  assert.equal(ready(g0), true);
  assert.equal(s.host.view().canStart, false, '全員が戻るまでは開始できない');
  // 結果画面にいる人は準備完了にできない。
  s.guests[1].setReady(true); s.net.flush();
  assert.equal(ready(s.guests[1].view().localPlayerId), false);
  // 全員が戻っても、先に押した準備完了は保たれる。
  s.guests[1].returnToLobby(); s.guests[2].returnToLobby(); s.net.flush();
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(ready('p0'), true);
  assert.equal(ready(g0), true);
});

test('PREPARE carries no sword images; guests fill them in from the roster they already acknowledged', () => {
  const s = setup();
  start(s);
  const prepare = s.links[0][0].sent.find(m => m.type === 'PREPARE');
  assert.ok(!JSON.stringify(prepare).includes('imageStr'));
  s.guests.forEach((g, i) => {
    const config = s.commands[i + 1].find(c => c.method === 'InitializeMultiplayer').data;
    assert.ok(config.players.every(p => p.swordData.imageStr === sword.imageStr));
  });
});

// ===== 名簿(ROSTER)は、その相手にまだ配っていない剣画像だけを載せる =====
// 以前は入室・剣の変更のたびに全員分の画像を全員へ配り直し、細い回線では名簿1通が数MBになって入室が時間切れになっていた

const swordOf = (name, image) => ({ name, hp: 100, attack: 50, weight: 50, imageStr: btoa(image) });
// 名簿のうち、画像が載っている人
const imagesIn = roster => roster.room.players.filter(p => p.swordData.imageStr).map(p => p.playerId).sort();
const rostersSince = (hostEnd, from) => hostEnd.sent.slice(from).filter(m => m.type === 'ROSTER');
const imageOf = (session, playerId) => session.room.players.find(p => p.playerId === playerId).swordData;

test('a newcomer gets the other sword images once, and the others get only the newcomer\'s', () => {
  const s = setup({}, 2, i => swordOf(`剣${i}`, `image-${i}`));
  const marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  const newcomerCommands = [];
  const newcomer = new RoomSession({ sword: swordOf('新入り', 'image-new'), now: () => s.host.now(), onUnity: c => newcomerCommands.push(c) });
  const [a, b] = s.net.link('peer-new'); s.host.attach(a); newcomer.attach(b); s.net.flush();

  s.links.forEach(([hostEnd], i) => assert.deepEqual(rostersSince(hostEnd, marks[i]).map(imagesIn), [['p3']],
    'The players already in the room receive only the newcomer\'s images.'));
  assert.deepEqual(rostersSince(a, 0).map(imagesIn), [['p0', 'p1', 'p2']], 'The newcomer is not sent its own images.');

  const expected = { p0: btoa('image-0'), p1: btoa('image-1'), p2: btoa('image-2'), p3: btoa('image-new') };
  for (const session of [...s.guests, newcomer])
    for (const p of session.room.players) {
      assert.equal(p.swordData.imageStr, expected[p.playerId]);
      assert.equal(p.swordData.swords[0].imageStr, expected[p.playerId]);
    }

  // そのまま始めても、全員の Unity に全員の正しい画像が渡る
  [s.host, ...s.guests, newcomer].forEach(p => p.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  for (const commands of [s.commands[0], s.commands[1], s.commands[2], newcomerCommands]) {
    const config = commands.find(c => c.method === 'InitializeMultiplayer').data;
    assert.equal(config.players.length, 4);
    for (const p of config.players) assert.equal(p.swordData.imageStr, expected[p.playerId]);
  }
});

test('changing a sword re-sends only that sword, and a change that keeps the image re-sends no image', () => {
  const s = setup({}, 2, i => swordOf(`剣${i}`, `image-${i}`));
  let marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.guests[0].updateSword(swordOf('改', 'image-1b')); s.net.flush();
  assert.deepEqual(rostersSince(s.links[1][0], marks[1]).map(imagesIn), [['p1']]);
  assert.deepEqual(rostersSince(s.links[0][0], marks[0]).map(imagesIn), [[]], 'The changer is not sent its own images back.');
  for (const guest of s.guests) assert.equal(imageOf(guest, 'p1').imageStr, btoa('image-1b'));

  // 名前だけ変えたときは、画像を配り直さない
  marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.guests[0].updateSword(swordOf('改名', 'image-1b')); s.net.flush();
  assert.deepEqual(rostersSince(s.links[1][0], marks[1]).map(imagesIn), [[]]);
  assert.equal(imageOf(s.guests[1], 'p1').name, '改名');
  assert.equal(imageOf(s.guests[1], 'p1').imageStr, btoa('image-1b'));

  // ホストが剣を変えたときも、ホストの画像だけ
  marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.host.updateSword(swordOf('ホスト改', 'image-0b')); s.net.flush();
  s.links.forEach(([hostEnd], i) => assert.deepEqual(rostersSince(hostEnd, marks[i]).map(imagesIn), [['p0']]));
  for (const guest of s.guests) assert.equal(imageOf(guest, 'p0').imageStr, btoa('image-0b'));
});

// 手持ち3本の剣。装備中の1枚（imageStr）は、App.jsx と同じく装備中の1本と同じ画像にする
const armory = (name, images, equippedIndex, main = images[equippedIndex]) => ({ name, hp: 100, attack: 50, weight: 50,
  imageStr: btoa(main), equippedIndex,
  swords: images.map((image, i) => ({ name: `${name}${i}`, hp: 100, attack: 50, weight: 50, imageStr: btoa(image), hiltType: '0', isEmpty: false })) });
const slotImages = swordData => swordData.swords.map(slot => slot.imageStr);
const timesIn = (message, image) => JSON.stringify(message).split(btoa(image)).length - 1;

test('the equipped sword\'s image travels once and is filled in on the other side', () => {
  const s = setup({}, 1, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 1));
  const join = s.links[0][1].sent.find(m => m.type === 'JOIN');
  assert.equal(timesIn(join, 'b1'), 1, 'The JOIN carries the equipped image once.');
  assert.equal(join.swordData.swords[1].imageStr, undefined);
  assert.deepEqual(slotImages(s.host.host.get('p1').swordData), ['a1', 'b1', 'c1'].map(x => btoa(x)), 'The host fills the slot back in.');

  const roster = s.links[0][0].sent.find(m => m.type === 'ROSTER');
  assert.equal(timesIn(roster, 'b0'), 1, 'The ROSTER carries the host\'s equipped image once.');
  const host = imageOf(s.guests[0], 'p0');
  assert.equal(host.imageStr, btoa('b0'));
  assert.deepEqual(slotImages(host), ['a0', 'b0', 'c0'].map(x => btoa(x)), 'The guest fills the slot back in.');
});

test('equipping another of one\'s own swords sends only the newly equipped image', () => {
  const s = setup({}, 2, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 1));
  const marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.guests[0].updateSword(armory('剣1', ['a1', 'b1', 'c1'], 2)); s.net.flush();
  const [roster] = rostersSince(s.links[1][0], marks[1]);
  const p1 = roster.room.players.find(p => p.playerId === 'p1').swordData;
  assert.equal(p1.imageStr, btoa('c1'));
  assert.deepEqual(slotImages(p1), [undefined, undefined, undefined], 'The swords the other side already has are not sent again.');
  const seen = imageOf(s.guests[1], 'p1');
  assert.equal(seen.equippedIndex, 2);
  assert.equal(seen.imageStr, btoa('c1'));
  assert.deepEqual(slotImages(seen), ['a1', 'b1', 'c1'].map(x => btoa(x)));
});

test('an equipped image that differs from the equipped sword is sent alongside it', () => {
  const s = setup({}, 1, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 0, `main${i}`));
  assert.deepEqual(slotImages(s.host.host.get('p1').swordData), ['a1', 'b1', 'c1'].map(x => btoa(x)));
  const host = imageOf(s.guests[0], 'p0');
  assert.equal(host.imageStr, btoa('main0'));
  assert.deepEqual(slotImages(host), ['a0', 'b0', 'c0'].map(x => btoa(x)));
});

// ===== 入室は装備中の1本の画像だけで済ませ、ほかの手持ちの剣は後から受け渡す =====
// ロビーに出るのは装備中の剣と本数だけなので、試合で使うほかの手持ちの剣は、開始までに届けばよい

const imagesSent = (messages, image) => messages.reduce((n, m) => n + timesIn(m, image), 0);

test('a newcomer enters with only the equipped image, and the other swords follow before the match can start', () => {
  const s = setup({}, 2, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 1));
  const marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  const newcomerCommands = [];
  const newcomer = new RoomSession({ sword: armory('新入り', ['an', 'bn', 'cn'], 1), now: () => s.host.now(),
    onUnity: c => newcomerCommands.push(c) });
  const [a, b] = s.net.link('peer-new');
  // ロビーに入ったあとに送る残りの剣（SWORD）を止めて、途中の様子を見る
  const held = []; const send = b.send;
  b.send = m => (m.type === 'SWORD' ? held.push(m) : send(m));
  s.host.attach(a); newcomer.attach(b); s.net.flush();

  const join = b.sent.find(m => m.type === 'JOIN');
  assert.equal(timesIn(join, 'bn'), 1, 'The JOIN carries the equipped image.');
  assert.equal(timesIn(join, 'an') + timesIn(join, 'cn'), 0, 'The other swords wait until the newcomer is in.');
  const [first] = rostersSince(a, 0);
  assert.deepEqual(['b0', 'b1', 'b2'].map(x => timesIn(first, x)), [1, 1, 1], 'The newcomer first gets only the equipped images.');
  assert.equal(['a0', 'c0', 'a1', 'c1', 'a2', 'c2'].reduce((n, x) => n + timesIn(first, x), 0), 0);
  assert.ok(newcomer.view().room.players.some(p => p.playerId === 'p3'), 'The newcomer is in the lobby.');
  // 入ってから、ほかの人の残りの剣が届く
  assert.deepEqual(slotImages(imageOf(newcomer, 'p1')), ['a1', 'b1', 'c1'].map(x => btoa(x)));
  s.links.forEach(([hostEnd], i) => {
    const rosters = rostersSince(hostEnd, marks[i]);
    assert.equal(imagesSent(rosters, 'bn'), 1, 'The others get the newcomer\'s equipped image.');
    assert.equal(imagesSent(rosters, 'an') + imagesSent(rosters, 'cn'), 0, 'They have not got the rest yet.');
  });
  // ロビーの「剣 N / 3」は最初から正しい
  for (const guest of s.guests) assert.equal(imageOf(guest, 'p3').swords.filter(slot => !slot.isEmpty).length, 3);

  // 残りの剣が届くまでは、全員が準備完了でも始められない
  [s.host, ...s.guests, newcomer].forEach(p => p.setReady(true)); s.net.flush();
  awaitReady(s); s.net.flush();
  assert.equal(s.host.view().canStart, false);
  assert.equal(s.guests[0].view().room.swordsLoading, true, 'Everyone sees that the swords are still loading.');

  held.forEach(m => send(m)); s.net.flush();
  assert.equal(s.host.view().room.players.find(p => p.playerId === 'p3').ready, true, 'The newcomer stays ready.');
  for (const guest of s.guests) assert.deepEqual(slotImages(imageOf(guest, 'p3')), ['an', 'bn', 'cn'].map(x => btoa(x)));
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
  s.host.prepare(); s.net.flush();
  for (const commands of [s.commands[0], s.commands[1], s.commands[2], newcomerCommands]) {
    const config = commands.find(c => c.method === 'InitializeMultiplayer').data;
    assert.equal(config.players.length, 4);
    for (const p of config.players) assert.equal(p.swordData.swords.filter(slot => slot.imageStr).length, 3);
  }
});

test('while someone is still entering, the other swords are held back and sent once they are in', () => {
  const s = setup({}, 2, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 1));
  const newcomer = new RoomSession({ sword: armory('新入り', ['an', 'bn', 'cn'], 1), now: () => s.host.now() });
  const [a, b] = s.net.link('peer-new');
  // 受け取りの返事を止めて、入室の途中のままにする
  const held = []; const send = b.send;
  b.send = m => (m.type === 'ROSTER_ACK' ? held.push(m) : send(m));
  s.host.attach(a); newcomer.attach(b); s.net.flush();

  const marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.guests[0].updateSword(armory('剣1', ['a1x', 'b1', 'c1'], 1)); s.net.flush();
  assert.equal(imagesSent(rostersSince(s.links[1][0], marks[1]), 'a1x'), 0, 'A sword that is not equipped waits while someone is entering.');
  assert.equal(imagesSent(rostersSince(s.links[1][0], marks[1]), 'an'), 0);

  held.forEach(m => send(m)); s.net.flush();
  assert.deepEqual(slotImages(imageOf(s.guests[1], 'p1')), ['a1x', 'b1', 'c1'].map(x => btoa(x)));
  assert.deepEqual(slotImages(imageOf(s.guests[1], 'p3')), ['an', 'bn', 'cn'].map(x => btoa(x)));
  assert.deepEqual(slotImages(imageOf(newcomer, 'p1')), ['a1x', 'b1', 'c1'].map(x => btoa(x)));
});

test('a guest missing one of the other swords reports a load failure instead of starting without it', () => {
  const s = setup({}, 3, i => armory(`剣${i}`, [`a${i}`, `b${i}`, `c${i}`], 1));
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.guests[0].room.players.forEach(p => { delete p.swordData.swords[0].imageStr; });
  s.host.prepare(); s.net.flush();
  assert.ok(!s.commands[1].some(c => c.method === 'InitializeMultiplayer'));
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(s.host.view().error, 'ゲームの初期化に失敗しました。');
});

test('an NPC boss taken out and put back is sent its sword image again', () => {
  const s = setup({ soloMode: true }, 2);
  s.host.setNpcBoss(true); s.net.flush();
  s.host.setNpcBoss(false); s.net.flush();
  for (const guest of s.guests) assert.equal(guest.room.players.some(p => p.playerId === 'npc'), false);
  const marks = s.links.map(([hostEnd]) => hostEnd.sent.length);
  s.host.setNpcBoss(true); s.net.flush();
  s.links.forEach(([hostEnd], i) => assert.deepEqual(rostersSince(hostEnd, marks[i]).map(imagesIn), [['npc']]));
  for (const guest of s.guests) assert.ok(imageOf(guest, 'npc').imageStr);
});

test('a guest missing a roster image reports a load failure instead of starting without it', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.guests[0].room.players.forEach(p => { delete p.swordData.imageStr; });
  s.host.prepare(); s.net.flush();
  assert.ok(!s.commands[1].some(c => c.method === 'InitializeMultiplayer'));
  assert.equal(s.host.view().room.phase, 'LOBBY');
  assert.equal(s.host.view().error, 'ゲームの初期化に失敗しました。');
});

test('guests see that everyone is ready but the swords are still loading', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  s.host.pump(); s.net.flush();
  assert.equal(s.guests[0].view().room.swordsLoading, true);
  s.advance(ASSETS_READY_DELAY); s.host.pump(); s.net.flush();
  assert.equal(s.host.view().canStart, true);
  assert.equal(s.guests[0].view().room.swordsLoading, false);
});

test('an aborted start tells every player why they are back in the lobby', () => {
  const s = setup();
  s.host.setReady(true); s.guests.forEach(g => g.setReady(true)); s.net.flush();
  awaitReady(s);
  s.host.prepare(); s.net.flush();
  const matchId = s.host.view().room.matchId;
  s.guests[1].unityEvent('LOAD_FAILED', { matchId }); s.net.flush();
  for (const p of [s.host, ...s.guests]) {
    assert.deepEqual(p.view().aborted, { matchId, reason: 'ゲームの初期化に失敗しました。' });
    assert.equal(p.view().room.phase, 'LOBBY');
  }
});

test('a guest sees its own ready toggle at once, before the host answers', () => {
  const s = setup();
  const guest = s.guests[0];
  const mine = () => guest.view().room.players.find(p => p.playerId === guest.view().localPlayerId);
  guest.setReady(true);
  assert.equal(mine().ready, true, 'ホストの返事を待たずに準備完了になる');
  s.net.flush();
  assert.equal(mine().ready, true);
  assert.equal(guest.pendingReady, null, 'ホストが受け付けたら先出しをやめる');
  guest.setReady(false);
  assert.equal(mine().ready, false);
  s.net.flush();
  assert.equal(mine().ready, false);
});

test('a ready toggle the host never accepts falls back after a while', () => {
  const s = setup();
  const guest = s.guests[0];
  const mine = () => guest.view().room.players.find(p => p.playerId === guest.view().localPlayerId);
  // ホストに届かない（readyVersion が古いなどで捨てられた）ときの代わり
  s.links[0][1].open = false;
  guest.setReady(true);
  assert.equal(mine().ready, true);
  s.links[0][1].open = true;
  s.advance(READY_PENDING_MS - 1); guest.pump();
  assert.equal(mine().ready, true);
  s.advance(1); guest.pump();
  assert.equal(mine().ready, false);
});

test('a joining guest shows up in the other lobbies only once its own lobby has the roster', () => {
  const s = setup({}, 1);
  const net = s.net;
  const [a, b] = net.link('peer-late');
  const late = new RoomSession({ sword, now: () => 0 });
  // 剣画像入りの ROSTER を受け取り終えるまで（＝本人の画面が「接続中」のあいだ）を、返事を止めて再現する
  const send = b.send;
  const held = [];
  b.send = m => { if (m.type === 'ROSTER_ACK') held.push(m); else send(m); };
  s.host.attach(a); late.attach(b); net.flush();
  const ids = v => v.room.players.map(p => p.playerId);
  assert.deepEqual(ids(s.host.view()), ['p0', 'p1']);
  assert.deepEqual(ids(s.guests[0].view()), ['p0', 'p1']);
  // 剣はまだ出さないが、その席に誰かが入ってきていることは分かる
  assert.deepEqual(s.host.view().room.joining, [2]);
  assert.deepEqual(s.guests[0].view().room.joining, [2]);
  assert.equal(late.view().room.joining, undefined);
  // 本人の画面には、自分の剣が入ったロビーが出ている
  assert.deepEqual(ids(late.view()), ['p0', 'p1', 'p2']);
  // 見えていない人がいるあいだは、開始もできない
  s.host.setReady(true); s.guests[0].setReady(true); net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, false);
  b.send = send; held.forEach(m => b.send(m)); net.flush();
  assert.deepEqual(ids(s.host.view()), ['p0', 'p1', 'p2']);
  assert.deepEqual(ids(s.guests[0].view()), ['p0', 'p1', 'p2']);
  assert.equal(s.host.view().room.joining, undefined);
  // 前からいた人の準備完了は、誰かが入ってきても外れない。入ってきた人が押せば開始できる
  assert.equal(s.guests[0].view().room.players.find(p => p.playerId === 'p1').ready, true);
  late.setReady(true); net.flush();
  awaitReady(s);
  assert.equal(s.host.view().canStart, true);
  // 入ってきた人が抜けても、残った人の準備完了は外れず、すぐ開始できる
  b.close(); net.flush(); s.host.pump();
  assert.deepEqual(ids(s.host.view()), ['p0', 'p1']);
  assert.equal(s.host.view().canStart, true);
});
