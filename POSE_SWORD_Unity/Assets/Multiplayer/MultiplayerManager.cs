using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using PoseSword.Multiplayer;
using TMPro;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.UI;

// Runs after the controllers' FixedUpdates. Manual simulation gives one explicit
// post-physics boundary for all collision callbacks and simultaneous eliminations.
[DefaultExecutionOrder(10000)]
public class MultiplayerManager : MonoBehaviour
{
    public bool IsHost { get; private set; }
    public bool IsPlaying { get { return phase == "PLAYING"; } }
    // ▼【修正】ローカル(シングルプレイ)は開始直後から物理演算が常に動いており、独楽はカウントダウン中も
    // その場で回り続け、剣は重力で沈む。以前はIsPlayingになるまでPhysics2D.Simulate自体を呼んでおらず、
    // マルチプレイだけカウントダウン中に完全静止していた。COUNTDOWN中もシミュレーションを進めるための判定
    public bool IsSimulating { get { return phase == "COUNTDOWN" || IsPlaying; } }
    public bool Active { get { return config != null; } }
    public string Phase => phase;
    // ▼【新規追加】React側ではカウントダウンを表示しないため、HostからSYNCで届く値(receivedCountdownRemaining)をそのまま使う
    // ▼【変更】ホストも、再生中のSYNCの値を使う(表示の遅延に合わせて、ゲストと同じタイミングで数字が変わる)
    public float CountdownRemaining => receivedCountdownRemaining;
    private MultiplayerConfig config;
    private MatchRules rules;
    private readonly Dictionary<string, SwordBattle> swords = new Dictionary<string, SwordBattle>();
    private readonly Dictionary<string, Rigidbody2D> bodies = new Dictionary<string, Rigidbody2D>();
    private readonly Dictionary<string, string> targets = new Dictionary<string, string>();
    private readonly Dictionary<string, int> sequences = new Dictionary<string, int>();
    private readonly Dictionary<string, float> inputTimes = new Dictionary<string, float>();
    private readonly Dictionary<string, bool> invulnerable = new Dictionary<string, bool>();
    // 物理を進める前に突進・必殺技の最中だったか。独楽モードでは、突進している側の攻撃は相手の無敵（竜巻）を破って通る
    private readonly Dictionary<string, bool> dashingAtStep = new Dictionary<string, bool>();
    private readonly Dictionary<string, MultiplayerPlayerState> syncTargets = new Dictionary<string, MultiplayerPlayerState>();
    private readonly List<Hit> hits = new List<Hit>();
    private readonly HashSet<string> forfeits = new HashSet<string>();
    // ▼【新規追加】場外（即死ゾーン）。床をすり抜けて落ち続けた剣を退場させ、試合を続けられるようにする。
    // 線は「表示中のステージの床・壁（当たり判定）の一番下」から FallOutMargin だけ下に引く。
    // 剣の一番上までがこの線より下に FallOutConfirmSteps ステップ続けていた時だけ場外にするので、
    // ステージの中で普通に動いている剣が場外になることは無い
    const float FallOutMargin = 10f;
    const int FallOutConfirmSteps = 10;
    private bool hasStageBottom;
    private float stageBottomY;
    private readonly HashSet<string> fallOuts = new HashSet<string>();
    private readonly Dictionary<string, int> belowStageSteps = new Dictionary<string, int>();
    private GameObject arena;
    // ▼【新規追加】分身突進・リーフシールドなど、本体以外の"付随体"をSYNCでクライアントへ配信するための登録簿（Host側で使用）
    private readonly Dictionary<string, (GameObject obj, string ownerId, Color color, int spriteIndex)> activeClones = new Dictionary<string, (GameObject, string, Color, int)>();
    private int cloneIdSeq;
    // ▼【新規追加】クライアント側で、SYNCで届いた分身の位置を再現するための見た目専用オブジェクト
    private readonly Dictionary<string, GameObject> cloneVisuals = new Dictionary<string, GameObject>();
    // ▼【新規追加】剣本体(syncTargets)と同様に、分身・シールドの見た目も毎フレーム補間で追従させるための目標値
    private readonly Dictionary<string, MultiplayerCloneState> cloneSyncTargets = new Dictionary<string, MultiplayerCloneState>();
    // ▼【新規追加】BattleCameraはマルチプレイ中は無効化しているため、代わりにこのマネージャー自身の
    // LateUpdate()でシェイク量を消費する（TriggerShakeはローカルのBattleCamera.TriggerShakeと同じ役割）
    private float shakeDuration, shakeMagnitude, shakeTotal;
    private bool shakeDecays, shakeRelative;
    private Vector3 lockedCameraPosition;
    private bool hasLockedCameraPosition;
    // ▼【新規追加】ダメージを伴わない柄迫り合い・壁バウンドの演出をSYNCでゲストにも伝えるための単調増加カウンタ
    private readonly Dictionary<string, int> clashSeq = new Dictionary<string, int>();
    // ▼【新規追加】QueueHitで受け取ったクリティカル/弱点情報を、同一tick内でApplyMultiplayerHealthへ渡すための一時置き場
    private readonly Dictionary<string, bool> criticalHitThisTick = new Dictionary<string, bool>();
    // ▼【新規追加】↑と同じクリティカル情報を、clashSeqと同じ単調増加カウンタ方式でSYNC経由でもゲストへ伝える
    private readonly Dictionary<string, int> critSeq = new Dictionary<string, int>();
    // ▼【新規追加】ダメージ数字用。QueueHitで受けたヒットの当たった位置とクリティカルかを、攻撃者→対象の組ごとに
    // このステップの間だけ覚えておく（MatchRulesは同じ組を1件にまとめるので、こちらも一番大きいヒットの位置を残す）
    // body：剣の本体で当てたか（分身・リーフシールドの攻撃では false）。撃破した側を止めるかどうかに使う
    private readonly Dictionary<(string attacker, string target), (int damage, Vector2 point, bool crit, bool body)> hitDetailsThisStep =
        new Dictionary<(string, string), (int, Vector2, bool, bool)>();
    // ▼【新規追加】撃破した側の手応え：相手の剣を本体で壊した剣だけを、ホストの物理で短く止める（試合全体は止めない）。
    // 止まっている間も当たり判定は残し、止める前の速度と回転を覚えておいて、解けたらそのまま動き出させる。
    // 止まっている間に倒された時は止めを打ち切り、速度は戻さずにやられ演出に任せる
    const float KillerFreezeSeconds = 0.3f;
    private readonly Dictionary<string, (int untilTick, Vector2 velocity, float angularVelocity, RigidbodyConstraints2D constraints)> killerFreezes =
        new Dictionary<string, (int, Vector2, float, RigidbodyConstraints2D)>();
    // Hostが次のSYNCで送るダメージの記録と、その通し番号。ゲストは表示済みの番号を覚えて二重表示を防ぐ
    // ▼【変更】送ったら消すのではなく、起きてから EventResendSeconds 秒の間は毎回のSYNCに載せ続ける(at は起きた実時間)。
    // 回線が詰まった相手には古いSYNCを送らず最新だけ送る(React の RoomSession)ので、1回にしか載せないと間のSYNCごと失われる
    private readonly List<(float at, MultiplayerHitEvent evt)> recentHitEvents = new List<(float, MultiplayerHitEvent)>();
    const float EventResendSeconds = 1f;
    private int hitEventSeq, shownHitEventSeq;
    // ▼【新規追加】撃破されてまだ消え切っていない剣と、残機制の抜け殻。消えるまでカメラの画角に含める
    private readonly List<Transform> extraCameraTargets = new List<Transform>();
    // ▼【新規追加】決着の一撃で倒された剣と、その撃破の数字。決着後のカメラはこれを基に寄る
    // （1人なら倒された剣を追い、2人以上（引き分けなど）なら撃破の数字の真ん中へ寄る）
    private readonly List<string> finalKoTargets = new List<string>();
    private readonly List<Transform> finalKoNumbers = new List<Transform>();
    private float finishCameraSize = -1f;
    const float FinishZoom = 1.7f;
    // ▼【修正】シーンに元々ある PL1Bar〜PL4Bar（HP赤/緑二重ゲージ・名前・SPバー）とカットイン・必殺技ボタンが
    // 乗っているCanvas。以前は多人数対応時に全Canvasを無効化していたため、これらが丸ごと表示されなくなっていた。
    // このCanvasだけは無効化対象から除外し、各プレイヤーのUI要素をここへ配線して使う
    private Canvas hudCanvas;
    // ▼【新規追加】Reactなど外部UI側ではカウントダウンを表示しないため、SceneController側の
    // countdownText（ローカルデモと共用のTMP）をマルチプレイ中もそのまま使って表示する
    private TMPro.TextMeshProUGUI countdownText;
    private string countdownUiPhase = "IDLE"; // countdownText自体の表示状態(前フレームのphase)の追跡用
    private float countdownGoHideAt;
    private string phase = "IDLE";
    private int physicsTick, syncTick, receivedTick = -1;
    private float countdownEnd, nextSync, nextTargetUpdate;
    private float receivedCountdownRemaining;
    // ▼【新規追加】表示の遅延。SYNCをため込んで「表示の遅延 秒前」を前後のSYNCの間で補間しながら見せる(SyncPlayback)。
    // ホストも自分が作ったSYNCを同じ経路で見るので、ホストとゲストの画面は同じだけ遅れて同じ滑らかさになる。
    // 物理と判定は従来どおりホストで遅れなく進み、遅れるのは見た目だけ(DisplayPoseDriver が本当の位置と表示用の位置を付け替える)
    // ▼【変更】遅延は自動で決める。各ゲストが「表示が止まらないために必要な遅延」を測ってホストへ知らせ(1秒ごと)、
    // ホストが全ゲストの最大を、下限と上限の間に収めて全員共通の遅延にする(SYNCに載せて配る)。
    // 上げる時はすぐ上げ、下げる時は数秒続いてからゆっくり下げる
    [Header("表示の遅延（ホスト・ゲスト共通、自動調整）")]
    [Tooltip("表示の遅延の上限(秒)。ゲストの回線がこれ以上を必要としても、ここで止める(その場合、そのゲストの画面はときどき一瞬止まる)。試合開始時はこの値から始める")]
    [FormerlySerializedAs("displayDelaySeconds")]
    public float maxDisplayDelaySeconds = 0.08f;
    [Tooltip("表示の遅延の下限(秒)。実際には「送る間隔の最大 + 10ms」より短くはならない(50回/秒なら30ms、30回/秒なら50ms)")]
    public float minDisplayDelaySeconds = 0.035f;
    // ▼【新規追加】SYNCを送る回数。物理(50回/秒)の刻みの上でしか作れないので、50なら物理を進めるたびに毎回(20ms一定)、
    // 30なら20ms・40msが交互になる(表示の遅延に効くのは長い方の40ms)。多いほど表示の遅延を短くできるが、通信量と処理が増える
    [Tooltip("1秒あたりのSYNCの送信回数の目安。50＝物理を進めるたびに毎回(20msごと)、30＝以前の設定(20ms・40msが交互)")]
    [Range(10, 50)]
    public int syncPerSecond = 50;
    // ホスト：各ゲストから届いた必要値と、届いた時刻(Time.unscaledTime)
    private readonly Dictionary<string, (float delay, float at)> guestDelays = new Dictionary<string, (float, float)>();
    private float delayLowerSince = -1f;
    // ゲスト：次に必要値をホストへ知らせる時刻
    private float nextDelayReport;
    const float DelayReportInterval = 1f, DelayReportExpiry = 5f, DelayLowerWait = 3f, DelayLowerRate = 0.01f;
    private readonly SyncPlayback playback = new SyncPlayback();
    private readonly List<MultiplayerSync> dueSnapshots = new List<MultiplayerSync>();
    // ホスト：表示用の位置に置き換える前の本当の位置(物理・判定が使う)。次の FixedUpdate / Update の先頭で戻す
    // ▼【変更】大きさ(巨大回転斬など)も、位置と同じく表示用の値に置き換えるので一緒に覚える
    private readonly Dictionary<Transform, (Vector3 pos, Quaternion rot, Vector3 scale)> truePoses = new Dictionary<Transform, (Vector3, Quaternion, Vector3)>();
    private bool displayPosesApplied;
    // 表示用の位置での各プレイヤーの重心。カメラはこれを追う(本当の位置の重心 currentCenterPosition は判定用のまま)
    private readonly Dictionary<string, Vector3> displayCenters = new Dictionary<string, Vector3>();
    // 決着(RESULT)後：ため込んだ残りのSYNCを再生し切ってから決着演出(FinishPresentation)を始めるための待ち
    private bool finishPresentationPending, playbackStopped;
    // 前後のSYNCでこれ以上離れていたら、補間せず(間を飛ばさず)次のSYNCが反映されるまで手前で待つ(持ち替えの出現位置への移動など)
    const float TeleportDistance = 6f;
    // 再生中のSYNCの段階(COUNTDOWN / PLAYING)。カウントダウンの表示と自分の操作の受け付けはこちらを見る(ホストの phase は表示より先に進む)
    private string displayPhase = "IDLE";
    // ホストが最後にSYNCを送った時刻(Time.unscaledTime)。物理が止まっている間の送信に使う
    private float lastSyncLocal = -100f;
    // ▼【新規追加】SYNCに付ける時刻の時計(実時間の秒)。物理を1回進めるたびに「その1回が実時間で何秒分か」(通常20ms、スロー中はもっと長い)
    // を足し、実時間より先へ進まず、35ms以上は遅れないようにする。物理が止まっている間に画面の更新から送るSYNCも、この時計の続きで時刻を付ける。
    // 以前は物理の時刻(fixedUnscaledTime)と画面の時刻(unscaledTime)を使い分けていたが、カットインやヒットストップの前後で
    // 両者が数百msずれ、ゲストには「SYNCが大きく遅れて届いた」ように見えて、必要な遅延が跳ね上がっていた
    private float syncClock = -1f, lastPhysicsStep = -100f;
    // 再生の時計に使う実時間。コマの区切り(unscaledTime)ではなく、その瞬間の時刻を使う(届いた時刻を正確に測るため)
    static float RealNow => (float)Time.realtimeSinceStartupAsDouble;
    // ホストの表示の遅延(秒)。ホストのカットインはこの分だけ遅らせて出す(SwordBattle)
    public float DisplayDelay => playback.Delay;
    private SimulationMode2D previousSimulationMode;
    private bool ownsSimulation;
    private BattleCamera battleCamera;
    // ▼【新規追加】残機モード関連。livesModeActiveはconfig.livesModeのコピーで、脱落時に次の剣へ
    // 持ち替えて延命する(=MatchRulesに複数本ぶんのHPを渡す)かどうかだけを左右する。
    // ownedSwordsByPlayerは各playerの手持ちの剣(現在装備中の剣から並び順)そのもので、残機モードの
    // ON/OFFに関わらず常に構築する(分身系必殺技の見た目バリエーションはモードを問わず使うため)。
    // spawnPositionByPlayerは持ち替え時に復帰させるスポーン座標、lifeIndexByPlayerはHost/Client双方で
    // 「今使っている剣が手持ちの何番目か」を覚えておくための追跡用(残機モードでなければ常に0のまま)
    private bool livesModeActive;
    public bool LivesModeActive => livesModeActive;
    // ▼【新規追加】残機モード：剣が壊れてから次の剣が出るまでの秒数。壊れた剣のやられ演出（とどめの印1.13秒
    // ＋吹き飛び0.75秒＋消える0.6秒＝約2.5秒）を見せ切ってから、少し間を置いて次の剣を出す。
    // 待っている間は場に剣が無い扱い（攻撃も被弾もしない）だが脱落ではない。演出の見た目を差し替えても
    // 試合の間合いが変わらないよう、演出の長さから計算せず固定の値にしている
    const float RespawnDelaySeconds = 2.8f;
    // 1vs3。boss(team 0)が1人、trio(team 1)が3人。有効な間だけ陣営と強化を使う。
    public const int BossTeam = 0;
    public const int TrioTeam = 1;
    public const int SoloModePlayers = 4;
    private bool soloModeActive;
    public bool SoloModeActive => soloModeActive;
    // 制圧が解ける時刻(Time.unscaledTime)。Hostは発動時に書き込み、ゲストはSYNCの残り秒数から
    // 同じ形に復元するので、IsSuppressed() は両方で同じように使える。
    private readonly Dictionary<string, float> suppressUntil = new Dictionary<string, float>();
    // 制圧中の頭上表示。
    private readonly Dictionary<string, TextMeshPro> suppressLabels = new Dictionary<string, TextMeshPro>();
    // 1vs3 専用HUD。ボスを上部中央に大きく、トリオ3人を下部に横並びで出す。
    // シーンには触らず実行時に組み立て、StopCurrent() で破棄して元のHUDへ戻す。
    [Header("1vs3 HUD（ボスを上に大きく、トリオ3人を下に横並び）")]
    [Tooltip("斜めの深さ(px)。0で長方形。左右の端が同じ向きに傾いた平行四辺形になる")]
    [SerializeField] float hudSlant = 18f;
    [SerializeField] Vector2 bossPanelSize = new Vector2(760, 132);
    [Tooltip("画面上端からボスパネルまでの距離")]
    [SerializeField] float bossPanelTop = 16f;
    [SerializeField] Color bossPanelColor = new Color(.16f, .06f, .24f, .82f);
    [SerializeField] Vector2 trioPanelSize = new Vector2(300, 96);
    [Tooltip("トリオパネル同士の間隔")]
    [SerializeField] float trioPanelGap = 18f;
    [Tooltip("画面下端からトリオパネルまでの距離")]
    [SerializeField] float trioPanelBottom = 16f;
    [SerializeField] Color trioPanelColor = new Color(.07f, .09f, .14f, .82f);
    [Tooltip("1vs3の間だけ必殺技ボタンをトリオパネルの右隣へ移す時の、パネルとの間・画面の右端との間の余白" +
        "(右隣に収まらず上へ逃がす時は、パネルの上端との間の余白)。ボタンが乗っているCanvasの単位")]
    [SerializeField] float soloUltimateButtonMargin = 12f;

    [Header("1vs3 HUD の文字サイズ")]
    [Tooltip("ボスの名前（👑＋剣名）")]
    [SerializeField] float bossNameFontSize = 30f;
    [Tooltip("ボスのHPの数値")]
    [SerializeField] float bossHpFontSize = 20f;
    [Tooltip("ボスのSPの数値")]
    [SerializeField] float bossSpFontSize = 18f;
    [Tooltip("トリオの名前（「2P 剣名」）")]
    [SerializeField] float trioNameFontSize = 20f;
    [Tooltip("トリオのHPの数値と、状態表示（あなた／操作不能／撃破）")]
    [SerializeField] float trioValueFontSize = 16f;

    // 掌握斬の動きと時間。Inspectorで調整する（本番のWebGLビルドにもこのシーンの値がそのまま入る）。
    // 全員が同じビルドを使うので、ホストとゲストで値が食い違うことはない。
    // ダメージ・吹き飛ばし・半径などの強さの値は、これまでどおり HostRoom.js の SOLO_BUFF で決める。
    [Header("1vs3：掌握斬の動き（吸引 → 溜め → 薙ぎ払い）")]
    [Tooltip("操作不能になる秒数（発動の瞬間から数える）。吸引＋溜め＋振りかぶり＋一回転を引いた残りが、ボスが自由に殴れる時間。" +
        "既定値は 6.0 −（2.2 + 0.6 + 0.3 + 360/1080）＝ 約2.57秒。演出の秒数を変えたら、ここも合わせて足し引きする")]
    [Min(0.1f)] public float suppressDuration = 6.0f;
    // 吸引は力で引っぱるのではなく、各自の元の位置から「ボスの周り」までの道筋を、決まった時間でなぞらせる。
    // 動き出しはゆっくり、途中で少し速まり、最後はじわっと止まる（重い物を引きずる動き）。行き過ぎて揺れ戻ることはない。
    [Tooltip("吸引：引き寄せている時間。長いほど重々しい")]
    [Min(0.05f)] public float judgmentPullSeconds = 2.2f;
    [Tooltip("吸引：最後にボスの中心からどれだけ離れたところで止めるか。0にすると全員が中心に重なる")]
    [Min(0f)] public float judgmentGatherRadius = 2.0f;
    [Tooltip("吸引：引きずられている間の、相手の剣のゆっくりした回転（度/秒）。0で回さない")]
    public float judgmentPullTumble = 90f;
    [Tooltip("吸引：動き出しの重さ。1で一定の速さ、大きいほど出だしがゆっくりで後半に寄せて動く")]
    [Range(1f, 4f)] public float judgmentPullHeaviness = 2.5f;
    [Tooltip("吸引の後の溜め（スロー）の時間。0で溜めなし")]
    [Min(0f)] public float judgmentHoldSeconds = 0.6f;
    [Tooltip("溜めに入った瞬間、吸い込まれた相手の速さ・回転に掛ける倍率（ボスは撃った場所で止まったまま）。0で完全に止まる、1でスローなし。" +
        "画面全体ではなく技に関わる剣だけが遅くなる")]
    [Range(0f, 1f)] public float judgmentHoldSlow = 0.15f;
    // 薙ぎ払いは巨大回転斬（SwordBattle.GiantSpinRoutine）を参考にした流れ：振りかぶり → ちょうど一回転 → 余韻。
    // 巨大回転斬と違い、剣の大きさは変えない。
    [Tooltip("薙ぎ払い：振りかぶりの時間。大きく引いてためを作り、一回転で一気に解き放つ")]
    [Min(0f)] public float judgmentSweepWindupSeconds = 0.3f;
    [Tooltip("薙ぎ払い：振りかぶりで回転と逆向きに引く角度（度）")]
    [Min(0f)] public float judgmentSweepWindupAngle = 60f;
    [Tooltip("薙ぎ払い：一回転の速さ（度/秒）。一回転にかかる時間は 360 ÷ この値（1080なら0.33秒）。既存の巨大回転斬と同じ1080")]
    [Min(1f)] public float judgmentSweepSpin = 1080f;
    [Tooltip("薙ぎ払い：1人斬るごとの画面の揺れの強さ")]
    [Min(0f)] public float judgmentHitShake = 0.6f;
    [Tooltip("薙ぎ払い：一回転した後、その場に止まる余韻")]
    [Min(0f)] public float judgmentSweepLingerSeconds = 0.15f;

    [Header("1vs3：ボスの必殺技")]
    [Tooltip("ボスが巨大回転斬（柄の必殺技 hiltType:\"1\"）を撃った時の巨大化の倍率。ボス以外は SwordBattle.giantSpinScale（6）のまま。" +
        "ボスはもともと SOLO_BUFF の scaleMultiplier（2.5）で大きくなっているので、見た目の大きさは素の剣の「2.5 × この値」倍になる")]
    [Min(1f)] public float bossGiantSpinScale = 6f;

    // 振りかぶりから一回転し終えるまでの時間（輪の演出の長さに使う）
    float JudgmentSweepActiveSeconds => judgmentSweepWindupSeconds + 360f / judgmentSweepSpin;
    // 薙ぎ払いの最初から最後まで（余韻まで）
    float JudgmentSweepTotalSeconds => JudgmentSweepActiveSeconds + judgmentSweepLingerSeconds;

    private GameObject soloHudRoot;
    // 1vs3の間だけ動かす必殺技ボタンと、その元の位置。StopCurrent()で必ず戻す。
    private RectTransform ultimateButtonRect;
    private Vector2 ultimateButtonHome;
    // ボタンの置き場所を測る元にしたトリオのパネルと、測った時の画面の大きさ。画面の大きさが変わったら測り直す
    private readonly List<RectTransform> soloTrioPanels = new List<RectTransform>();
    private Vector2Int ultimateButtonPlacedFor;
    private Vector2Int screenSizeLastFrame;
    private Sprite slantSprite;
    // 実行時に作る文字が使うフォント。シーンで使われているものに揃える。
    private TMP_FontAsset hudFont;
    private readonly List<GameObject> hiddenSceneBars = new List<GameObject>();
    private readonly Dictionary<string, TextMeshProUGUI> soloHudStates = new Dictionary<string, TextMeshProUGUI>();
    private Image bossSpFill;
    // 制圧の対象領域を示す輪。撃てる間の下見と、撃った瞬間の明滅に使う（どちらも全員の画面に出る）。
    private SpriteRenderer suppressRange;
    private Sprite suppressRangeSprite;
    private string bossPlayerId;
    // 掌握を撃った回数と、撃った場所。Hostが撃つたびに回数を増やしてSYNCに載せ、ゲストは回数が増えたのを見て輪を出す。
    // 以前は「誰かが拘束され始めた」ことで検知していたが、それだと範囲に誰もいない空振りの時に
    // ゲストの画面に輪が出なかった（ボスがゲストなら本人の画面にも出ない）。
    private int judgmentSeq;
    private Vector3 judgmentSyncCentre;
    private int receivedJudgmentSeq = -1;
    // 掌握の2段目（引き寄せ → 薙ぎ払い）の進行状態。対象は発動時に確定し、途中で増減しない。
    private readonly List<string> judgmentTargets = new List<string>();
    private Vector3 judgmentCentre;
    private float judgmentStrikeAt;
    // 薙ぎ払いの最中か、と、終わっているはずの時刻。途中でボスが倒れて薙ぎ払いの後始末が呼ばれなくても、
    // この時刻を過ぎたら残っている相手の重力を戻す（宙に浮いたままにしない）
    private bool judgmentSweeping;
    // 吸引開始から薙ぎ払いが終わるまで、ボスの剣と範囲内の相手の剣の当たり判定を切っておく。
    // 切っておかないと、引き寄せた相手が先にボスの剣へ普通にぶつかり、衝突のダメージと弾き返しで
    // 薙ぎ払う前に吹き飛んでしまう。切った組を覚えておき、同じ組だけ戻す（大回転斬の味方すり抜けと同じ作法）
    // 掌握斬を撃ってから薙ぎ払いが終わるまで、ボスを撃った場所に縫い止める。移動の入力も受け付けない
    private bool judgmentRooted;
    private Vector2 judgmentRootPosition;
    // 吸引の道筋。各自の撃たれた瞬間の位置と、最後に止める位置（ボスの周り）
    private readonly Dictionary<string, (Vector2 from, Vector2 to)> judgmentPullPaths = new Dictionary<string, (Vector2 from, Vector2 to)>();
    private readonly List<(Collider2D boss, Collider2D target)> judgmentIgnoredContacts = new List<(Collider2D boss, Collider2D target)>();
    private float judgmentSweepDeadline;
    // 吸引が終わって溜め（スロー）に入る時刻と、入った時の減速を済ませたか
    private float judgmentHoldAt;
    private bool judgmentHoldStarted;
    private bool judgmentPending;
    // 吸引中だけ重力を切るので、元の値を預かっておく
    private readonly Dictionary<string, float> judgmentGravity = new Dictionary<string, float>();
    // 輪の演出の起点。Hostは発動時、ゲストは同期で judgmentSeq が増えた瞬間に入れる。
    // どちらも soloBuff の溜め時間を持っているので、同じ時間割で動かせる。
    private float judgmentVisualStart = -999f;
    const float JudgmentBurstSeconds = 0.35f;

    void RestoreJudgmentGravity()
    {
        foreach (var pair in judgmentGravity)
            if (bodies.ContainsKey(pair.Key)) bodies[pair.Key].gravityScale = pair.Value;
        judgmentGravity.Clear();
    }

    // 1人分だけ重力を元へ戻す（薙ぎ払いで斬られた相手から順に落ちていくように）
    void RestoreGravity(string playerId)
    {
        if (playerId == null || !judgmentGravity.TryGetValue(playerId, out var gravity)) return;
        if (bodies.ContainsKey(playerId)) bodies[playerId].gravityScale = gravity;
        judgmentGravity.Remove(playerId);
    }
    private Dictionary<string, List<SwordSlotData>> ownedSwordsByPlayer;
    private Dictionary<string, Vector3> spawnPositionByPlayer;
    private readonly Dictionary<string, int> lifeIndexByPlayer = new Dictionary<string, int>();
    // ▼【新規追加】分身系必殺技(オレ達アタック/オレ達シールド)が「装備していない手持ちの剣」の
    // 見た目を使えるよう、各playerの手持ちの剣の画像から一度だけ生成したSpriteをキャッシュしておく
    private readonly Dictionary<string, Sprite[]> lifeSpriteCache = new Dictionary<string, Sprite[]>();

    // ▼【新規追加】表示用の位置の付け外しを、他のどのスクリプトよりも先に行う部品を自分に付ける(DisplayPoseDriver 参照)
    void Awake()
    {
        var driver = GetComponent<DisplayPoseDriver>();
        if (driver == null) driver = gameObject.AddComponent<DisplayPoseDriver>();
        driver.manager = this;
    }

    void Start() { Emit("READY", new MultiplayerCommand()); }

    [UnityEngine.Scripting.Preserve]
    public void InitializeMultiplayer(string json)
    {
        var next = JsonUtility.FromJson<MultiplayerConfig>(json);
        if (next == null || string.IsNullOrEmpty(next.matchId)) return;
        if (config != null && config.matchId == next.matchId) return;
        StopCurrent();
        config = next;
        IsHost = config.isHost;
        phase = "LOADING";
        try
        {
            ValidateConfig();
            var scene = GetComponent<SceneController>();
            var network = GetComponent<NetworkManager>();
            if (scene == null || network == null || network.playerSwords.Length < 2 || network.playerSwords[0] == null || scene.hostGenerator == null)
                throw new InvalidOperationException("Missing sword template in scene.");
            // ▼【修正】autoTestOnStart(ローカルデモ)が先に走っていた場合、CountdownCameraRoutineを
            // 道連れで止めるとcountdownTextが"3"のまま誰にも更新されず残ってしまっていた。
            // マルチプレイ自身のCOUNTDOWNフェーズでこのテキストを引き継いで表示するので、ここでは
            // 古いローカルデモの進行だけを止める（テキスト自体はUpdate()側で生きたまま更新する）
            scene.StopAllCoroutines();
            scene.autoTestOnStart = false;
            // ▼【修正】autoTestOnStart(ローカルデモ)がp3HudTemplate/p4HudTemplate未設定のまま
            // 3・4人目を動的生成すると、WireClonedHudがHPバー・名前表示などを複製してしまう。
            // このクローンはStartBattle()が再度呼ばれない限り自分では破棄されないため、
            // 本番のマルチプレイ対戦がそのまま始まると「消したはずの名前表示等が残って見える」
            // 不具合の原因になっていた。マルチプレイ開始時に必ず一度破棄しておく
            scene.ClearDynamicObjects();
            countdownText = scene.countdownText;
            countdownUiPhase = "IDLE";
            if (countdownText != null) countdownText.gameObject.SetActive(false);
            network.enabled = false;
            network.isHost = IsHost;
            scene.hostGenerator.generateOnStart = false;
            scene.clientGenerator.generateOnStart = false;
            // ▼【修正】PL1〜PL4Bar・必殺技ボタン・カットインが乗っているCanvasだけは無効化しない。
            // 以前は無条件に全Canvasを無効化しており、これらが丸ごと表示されなくなっていた
            var templateBattle = network.playerSwords[0].GetComponent<SwordBattle>();
            hudCanvas = templateBattle != null && templateBattle.specialAttackButton != null
                ? templateBattle.specialAttackButton.GetComponentInParent<Canvas>() : null;
            // ▼【重要】playerSwords[0]/[1]（旧1v1用テンプレート）自身も、シーンロード時に自分のTryUltimateを
            // この共有ボタンへリスナー登録済み。Canvasを無効化しなくなった今、isLocalControlledをfalseにして
            // TryUltimate側の既存ガード（自分の操作キャラでなければ即return）で無害化しておく
            // ▼【修正】0/1だけでなく2/3も同様に処理する。SceneController.autoTestOnStartが有効なまま
            // 4人用のdebugBattleJsonFileでベースのオートテストが一瞬先に走ると、3・4人目用に動的生成された
            // 剣(playerSwords[2]/[3])が非表示にされず残り、MultiplayerManagerが新しく生成する3・4人目の剣と
            // 同じスポーン座標に重なって表示されてしまっていた
            for (int i = 0; i < network.playerSwords.Length; i++)
            {
                var templateSword = network.playerSwords[i];
                if (templateSword == null) continue;
                var templateController = templateSword.GetComponent<SwordController>();
                if (templateController != null) templateController.isLocalControlled = false;
                templateSword.SetActive(false);
            }
            SwordController.isKomaMode = config.gameMode == "1";
            // ▼【修正】以前は両方とも非表示にして、コードで生成した簡易な壁4枚だけのアリーナに差し替えていたが、
            // それだと背景美術も、SceneController側で校正済みの3〜4人用スポーン座標の前提となる床の高さ等も失われていた。
            // ゲームモードに応じた本来のステージ（床・壁のコライダー込み）をそのまま使う
            // ▼【新規追加】剣モードは2人用(SwordStage)と3・4人用(SwordStage_3)でステージを使い分ける
            bool use3PSwordStage = !SwordController.isKomaMode && config.players.Length >= 3;
            if (network.swordStage != null) network.swordStage.SetActive(!SwordController.isKomaMode && !use3PSwordStage);
            if (network.swordStage3P != null) network.swordStage3P.SetActive(use3PSwordStage);
            if (network.komaStage != null) network.komaStage.SetActive(SwordController.isKomaMode);
            MeasureStageBottom(network.swordStage, network.swordStage3P, network.komaStage);
            foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
                if (canvas != hudCanvas) canvas.enabled = false;
            // ▼【新規追加】autoTestOnStart(ローカルデモ)や前回の対戦でPL3Bar/PL4Barが表示状態のまま
            // 残っていることがあるため、SceneController.StartBattle()と同じく今回の対戦人数に合わせて
            // 明示的に表示/非表示を揃える(これが無いと2〜3人戦でも4人分のHPバーが残って見えてしまう)
            SceneController.SetHudTemplateVisible(scene.p3HudTemplate, config.players.Length >= 3);
            SceneController.SetHudTemplateVisible(scene.p4HudTemplate, config.players.Length >= 4);
            // ▼【修正】enabled=falseで止めるだけだと、ちょうどチュートリアルの文字が流れている
            // 最中(黒い帯が表示中)だった場合にUpdate()が二度と回らなくなり、帯を隠す処理
            // (UpdateBarVisibility)も一緒に止まってしまい、帯が表示されたまま残ってしまっていた。
            // 止める前に必ず明示的に非表示にしてから無効化する
            foreach (var tutorial in FindObjectsByType<TutorialManager>(FindObjectsSortMode.None))
            {
                tutorial.ForceHideAndStop();
                tutorial.enabled = false;
            }
            if (BackgroundManager.Instance != null) BackgroundManager.Instance.enabled = false;
            if (CutinManager.Instance != null) CutinManager.Instance.StopCutin();
            Time.timeScale = 1;
            SwordBattle.isRoundStarted = false;
            SwordBattle.matchEnded = false;
            battleCamera = Camera.main == null ? null : Camera.main.GetComponent<BattleCamera>();
            if (battleCamera != null) battleCamera.enabled = false;

            previousSimulationMode = Physics2D.simulationMode;
            Physics2D.simulationMode = SimulationMode2D.Script;
            ownsSimulation = true;
            arena = new GameObject("MultiplayerArena");
            // ▼【新規追加】各playerの手持ちの剣(現在装備中の剣→残りの順)を先に確定させる。これは分身系
            // 必殺技の見た目バリエーションに使うため残機モードのON/OFFに関わらず常に構築する。
            // MatchRulesへ渡すHPの並びだけは残機モードの時だけ複数本ぶん、そうでなければ従来通り1本分のみ
            livesModeActive = config.livesMode;
            soloModeActive = config.soloMode;
            bossPlayerId = soloModeActive
                ? config.players.First(p => p.team == BossTeam).playerId : null;
            ownedSwordsByPlayer = config.players.ToDictionary(p => p.playerId, p => BuildOwnedSwords(p.swordData));
            lifeIndexByPlayer.Clear();
            foreach (var p in config.players) lifeIndexByPlayer[p.playerId] = 0;
            rules = new MatchRules(config.players.Select(p => p.playerId).ToArray(),
                config.players.Select(p => livesModeActive
                    ? ownedSwordsByPlayer[p.playerId].Select(l => BuffedHp(p, l.hp)).ToArray()
                    : new[] { BuffedHp(p, p.swordData.hp) }).ToArray(),
                // 陣営を渡すのは1vs3の時だけ。渡さなければ MatchRules は従来どおりの個人戦として動く。
                soloModeActive ? config.players.Select(p => p.team).ToArray() : null,
                // MatchRules は物理のステップ単位で進むので、待ち時間もステップ数に直して渡す
                Mathf.CeilToInt(RespawnDelaySeconds / Time.fixedDeltaTime));
            // ▼ 壁も含めて自作していた即席アリーナをやめ、SceneController側の校正済み座標(GetSpawnPositions)を使う
            Vector3[] spawnPositions = scene.GetSpawnPositions(config.players.Length, soloModeActive);
            spawnPositionByPlayer = config.players.ToDictionary(p => p.playerId, p => spawnPositions[p.spawnIndex]);
            // ▼【修正】刀身の太さは、ローカル(3・4人目の動的生成)と同じくSceneController.generators[0]の値を基準にする。
            // 以前はhostGeneratorという別枠の値を使っており、Inspector設定次第でローカルとサイズがズレていた
            float bladeWidth = scene.generators != null && scene.generators.Length > 0 && scene.generators[0] != null
                ? scene.generators[0].targetBladeWidth : scene.hostGenerator.targetBladeWidth;
            float maxBladeLength = scene.generators != null && scene.generators.Length > 0 && scene.generators[0] != null
                ? scene.generators[0].maxBladeLength : scene.hostGenerator.maxBladeLength;
            foreach (var player in config.players) CreateSword(player, network.playerSwords[0], bladeWidth, maxBladeLength, spawnPositions[player.spawnIndex]);
            // 1vs3 は「1人 対 3人」の構図が伝わる専用HUDに差し替える。剣を作り終えてから配線する。
            if (soloModeActive) BuildSoloHud();
            physicsTick = 0; syncTick = 0; receivedTick = -1; nextSync = 0; nextTargetUpdate = 0;
            ResetPlayback();
            hitEventSeq = 0; shownHitEventSeq = 0; recentHitEvents.Clear(); hitDetailsThisStep.Clear(); killerFreezes.Clear();
            fallOuts.Clear(); belowStageSteps.Clear();
            extraCameraTargets.Clear(); finalKoTargets.Clear(); finalKoNumbers.Clear(); finishCameraSize = -1f;
            StartCoroutine(CompleteInitialization());
        }
        catch (Exception e)
        {
            Debug.LogError("Multiplayer initialization failed: " + e);
            string matchId = config.matchId;
            StopCurrent();
            Emit("LOAD_FAILED", new MultiplayerCommand { matchId = matchId });
        }
    }

    void ValidateConfig()
    {
        if (config.players == null || config.players.Length < 2 || config.players.Length > 4 || !new[] { "0", "1" }.Contains(config.gameMode) ||
            !config.players.Any(p => p != null && p.playerId == config.localPlayerId) ||
            config.players.Any(p => p == null || p.swordData == null || string.IsNullOrEmpty(p.playerId)) ||
            config.players.Select(p => p.playerId).Distinct().Count() != config.players.Length ||
            config.players.Select(p => p.slotIndex).OrderBy(i => i).Where((slot, i) => slot != i).Any() ||
            config.players.Select(p => p.spawnIndex).OrderBy(i => i).Where((slot, i) => slot != i).Any())
            throw new ArgumentException("Invalid multiplayer roster.");
        ValidateTeams();
        config.players = config.players.OrderBy(p => p.slotIndex).ToArray();
    }

    // 1vs3の編成を確かめる。ここを通さないと、陣営が壊れたまま試合が始まって
    // 味方に攻撃が通る／決着が付かない、といった状態になりうる。
    void ValidateTeams()
    {
        if (!config.soloMode)
        {
            // 通常の試合では陣営を使わない。全員0で来るはずで、そうでなければ設定が壊れている。
            // NPCは1vs3のボス専用なので、通常の試合に混ざっていたら同じく設定が壊れている。
            if (config.players.Any(p => p.team != BossTeam || p.isNpc))
                throw new ArgumentException("A normal match must not carry teams.");
            return;
        }
        // ▼【新規追加】NPCはボス1人だけ。トリオ側にNPCがいると誰も入力しない剣が味方に混ざってしまう
        if (config.players.Count(p => p.isNpc) > 1 || config.players.Any(p => p.isNpc && p.team != BossTeam))
            throw new ArgumentException("Only the boss may be an NPC.");
        if (config.players.Length != SoloModePlayers || config.soloBuff == null ||
            config.players.Any(p => p.team != BossTeam && p.team != TrioTeam) ||
            config.players.Count(p => p.team == BossTeam) != 1 ||
            config.players.Count(p => p.team == TrioTeam) != SoloModePlayers - 1)
            throw new ArgumentException("A solo match requires one boss and three opponents.");
        var buff = config.soloBuff;
        if (!IsUsableMultiplier(buff.hpMultiplier) || !IsUsableMultiplier(buff.attackMultiplier) ||
            !IsUsableMultiplier(buff.spGainMultiplier) || !IsUsableMultiplier(buff.scaleMultiplier) ||
            !IsUsableMultiplier(buff.maxSp) ||
            !IsUsableMultiplier(buff.suppressRadius) ||
            !IsUsableMultiplier(buff.judgmentDamageMultiplier) || !IsUsableMultiplier(buff.judgmentKnockback))
            throw new ArgumentException("The solo buff carries an unusable value.");
    }

    static bool IsUsableMultiplier(float value)
    {
        return value > 0f && !float.IsNaN(value) && !float.IsInfinity(value);
    }

    bool IsBoss(MultiplayerPlayerConfig player) { return soloModeActive && player.team == BossTeam; }

    // ボスのHPだけを差し替えた複製を返す。元の設定は他の用途(控えの剣の絵など)でも使うので壊さない。
    SwordData BuffedSwordData(MultiplayerPlayerConfig player)
    {
        if (!IsBoss(player)) return player.swordData;
        var copy = JsonUtility.FromJson<SwordData>(JsonUtility.ToJson(player.swordData));
        copy.hp = BuffedHp(player, copy.hp);
        return copy;
    }

    // 制圧の対象領域。半径いっぱいの輪を描いて「どこまで届くか」を見せる。
    // ・下見（全員）：ゲージが満タンで撃てる間、ボスの周りに薄く出し続ける。ボス本人には狙いの目安、
    //   3人側には「今近づくと掌握される」という警告になる。SPと最大SPはゲストにも同期されているので全員で同じ判定になる
    // ・明滅（全員）：撃った瞬間に濃く出す。判定は発動時の一度きりなので、輪はその場に置いたまま動かさない。
    //   吸引ですぼまり → 溜めの間はすぼまったまま脈打ち → 薙ぎ払いで広がって消える
    void UpdateSuppressRange()
    {
        if (!soloModeActive || config.soloBuff == null) { HideSuppressRange(); return; }
        var buff = config.soloBuff;
        float elapsed = Time.unscaledTime - judgmentVisualStart;
        float holdEnd = judgmentPullSeconds + judgmentHoldSeconds;
        // 広がって消えるまでの時間は、一回転し終えるまでに合わせる（短すぎると振り抜く前に輪が消える）
        float burstSeconds = Mathf.Max(JudgmentBurstSeconds, JudgmentSweepActiveSeconds);
        bool pulling = elapsed >= 0f && elapsed < judgmentPullSeconds;
        bool holding = elapsed >= judgmentPullSeconds && elapsed < holdEnd;
        bool bursting = elapsed >= holdEnd && elapsed < holdEnd + burstSeconds;

        SwordBattle boss = bossPlayerId != null && swords.ContainsKey(bossPlayerId) ? swords[bossPlayerId] : null;
        bool aiming = !pulling && !holding && !bursting && boss != null && IsPlaying && boss.IsAlive &&
            boss.currentSp >= boss.maxSp && !IsSuppressed(boss.PlayerId);
        if (!pulling && !holding && !bursting && !aiming) { HideSuppressRange(); return; }

        if (suppressRange == null) BuildSuppressRange();
        if (suppressRange == null) return;

        float diameter;
        float alpha;
        if (pulling)
        {
            // 輪が中心へすぼまっていく。これが「吸い込まれている」ことの一番の手がかりになる
            float t = elapsed / judgmentPullSeconds;
            // 相手が引きずられる動きと同じ曲線ですぼめる
            diameter = Mathf.Lerp(buff.suppressRadius * 2f, buff.suppressRadius * 0.35f, HeavyEase(t, judgmentPullHeaviness));
            alpha = Mathf.Lerp(0.35f, 0.95f, t);
        }
        else if (holding)
        {
            // 溜め：すぼまった大きさのまま、鼓動のように小さく脈打たせる（1秒に約3回）
            float pulse = Mathf.Sin((elapsed - judgmentPullSeconds) * Mathf.PI * 6f);
            diameter = buff.suppressRadius * (0.35f + 0.04f * pulse);
            alpha = 0.95f;
        }
        else if (bursting)
        {
            // 薙ぎ払いに合わせて広がって消える
            float t = (elapsed - holdEnd) / burstSeconds;
            diameter = Mathf.Lerp(buff.suppressRadius * 0.35f, buff.suppressRadius * 2.6f, t);
            alpha = Mathf.Lerp(0.95f, 0f, t);
        }
        else
        {
            diameter = buff.suppressRadius * 2f;
            alpha = 0.28f;
        }

        Vector3 centre = aiming ? boss.currentCenterPosition : judgmentCentre;
        centre.z = 0.5f;   // 剣より奥に置いて、輪が剣を隠さないようにする
        suppressRange.transform.position = centre;
        // スプライトは直径1として作ってあるので、拡大率がそのまま直径になる
        suppressRange.transform.localScale = Vector3.one * diameter;
        suppressRange.color = new Color(.78f, .45f, 1f, alpha);
        if (!suppressRange.gameObject.activeSelf) suppressRange.gameObject.SetActive(true);
    }

    void HideSuppressRange()
    {
        if (suppressRange != null && suppressRange.gameObject.activeSelf) suppressRange.gameObject.SetActive(false);
    }

    // 輪の画像をその場で作る。プロジェクトの素材には手を入れず、StopCurrent() で破棄する。
    void BuildSuppressRange()
    {
        const int size = 128;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        texture.wrapMode = TextureWrapMode.Clamp;
        var pixels = new Color32[size * size];
        float half = size / 2f;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            // 中心からの距離を0〜1に直し、縁だけを濃く、内側はうっすら塗る
            float distance = Mathf.Sqrt((x + .5f - half) * (x + .5f - half) + (y + .5f - half) * (y + .5f - half)) / half;
            byte alpha = distance > 1f ? (byte)0 : distance > 0.93f ? (byte)255 : (byte)40;
            pixels[y * size + x] = new Color32(255, 255, 255, alpha);
        }
        texture.SetPixels32(pixels);
        texture.Apply();
        // pixelsPerUnit を size にすると、拡大率1のときちょうど直径1ユニットになる
        suppressRangeSprite = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(.5f, .5f), size);

        var obj = new GameObject("SuppressRange");
        obj.transform.SetParent(arena != null ? arena.transform : null, false);
        suppressRange = obj.AddComponent<SpriteRenderer>();
        suppressRange.sprite = suppressRangeSprite;
        obj.SetActive(false);
    }

    // 制圧されている相手の頭上に残り秒数を出す。ホストもゲストも suppressUntil を持っているので
    // 同じ表示になる。表示は剣ごとに1つ作って使い回し、StopCurrent() でまとめて消える。
    void UpdateSuppressLabels()
    {
        if (!soloModeActive) return;
        foreach (var pair in swords)
        {
            float remaining = SuppressRemaining(pair.Key);
            TextMeshPro label;
            if (!suppressLabels.TryGetValue(pair.Key, out label) || label == null)
            {
                if (remaining <= 0f) continue;
                // 有効なまま TextMeshPro を足すとフォントを入れる前にメッシュを作ろうとして警告が出るので、非表示で作る
                // （表示は下の SetActive(show) で行う）
                var labelObj = new GameObject("SuppressLabel");
                labelObj.SetActive(false);
                label = labelObj.AddComponent<TextMeshPro>();
                label.transform.SetParent(pair.Value.transform, false);
                label.transform.localPosition = new Vector3(0, 3.2f, -0.2f);
                label.fontSize = 5; label.alignment = TextAlignmentOptions.Center;
                label.color = new Color(.78f, .45f, 1f);
                var font = FindHudFont();
                if (font != null) label.font = font;
                suppressLabels[pair.Key] = label;
            }
            bool show = remaining > 0f && pair.Value.IsAlive;
            if (show) label.text = "操作不能 " + Mathf.CeilToInt(remaining);
            if (label.gameObject.activeSelf != show) label.gameObject.SetActive(show);
        }
    }

    // ===== 1vs3 専用HUD =====
    // 対称戦の4枠並びでは「誰がボスか」も「ボスがいつ掌握斬を撃てるか」も伝わらない。
    // ボスを上部中央に大きく1本（全員が見る共通の目標）、トリオ3人を下部に横並びにして、
    // 画面の配置そのもので1対3の構図を示す。
    void BuildSoloHud()
    {
        var font = FindHudFont();
        HideSceneHudBars();

        soloHudRoot = new GameObject("SoloHud", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        var canvas = soloHudRoot.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 50;
        var scaler = soloHudRoot.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);

        var bossConfig = config.players.First(p => p.team == BossTeam);
        BuildBossPanel(swords[bossConfig.playerId], font);

        var trio = config.players.Where(p => p.team == TrioTeam).OrderBy(p => p.slotIndex).ToArray();
        soloTrioPanels.Clear();
        for (int i = 0; i < trio.Length; i++)
            soloTrioPanels.Add(BuildTrioPanel(swords[trio[i].playerId], trio[i].slotIndex, i, trio.Length, font));
        PlaceUltimateButtonForSolo();
    }

    // トリオのHPパネルは画面下端に3枚並ぶので、真ん中の1枚が画面下中央の必殺技ボタンへ重なる。
    // ボタンは画面中央アンカー、パネルは下端アンカーなので重なり具合は画面の縦横比で変わり、
    // 実際に遊ぶ16:9ではボタンの下半分がパネルの裏に入る。SoloHudのCanvasはsortingOrderが上で、
    // しかもGraphicRaycasterを持たない(=押せるのにパネルの裏で見えないだけ)ため、隠れた下端を
    // 狙った指がボタンの外へ落ち、通常タップ(ジャンプ/小ダッシュ)としてSPを消費→必殺技のラインを
    // 割ってボタンごと消える、という形で「押しても必殺技が出ない」ように見えていた。
    // ▼【修正】以前はパネルの上端より上へ逃がしていたが、それだとボタンが画面の中ほどまで上がり、
    // 指が届きにくく戦場の見通しも塞いでいた。パネルの並びの右隣(パネルの下端と同じ高さ)へ移す。
    // 右下は右手の親指の定位置で、必殺技ボタンの置き場として馴染みもある。
    // 縦横比によって右隣に収まらない時だけ、従来どおりパネルの上へ逃がす。
    // 必要な量は縦横比で変わるので実寸から出し、試合が終わったら必ず元の位置へ戻す。
    // 画面の大きさが変わったら、元の位置へ戻してから測り直す（FollowScreenSizeForUltimateButton）。
    void PlaceUltimateButtonForSolo()
    {
        RestoreUltimateButton();
        ultimateButtonPlacedFor = new Vector2Int(Screen.width, Screen.height);
        if (hudCanvas == null) return;
        var button = hudCanvas.transform.Find("SpecialAttackButtonPL1") as RectTransform;
        if (button == null) return;
        // 作ったばかりのパネルは、このフレームのレイアウトを回すまで実寸を返さない
        Canvas.ForceUpdateCanvases();
        // ScreenSpaceOverlayのCanvasでは、RectTransformのワールド座標がそのまま画面ピクセル
        var corners = new Vector3[4];
        float panelTop = float.NegativeInfinity, panelRight = float.NegativeInfinity;
        float panelBottom = float.PositiveInfinity;
        foreach (var panel in soloTrioPanels)
        {
            if (panel == null) continue;
            panel.GetWorldCorners(corners);
            panelTop = Mathf.Max(panelTop, corners[1].y);
            panelRight = Mathf.Max(panelRight, corners[2].x);
            panelBottom = Mathf.Min(panelBottom, corners[0].y);
        }
        if (float.IsNegativeInfinity(panelTop)) return;
        float scale = Mathf.Max(hudCanvas.scaleFactor, .0001f);
        float margin = soloUltimateButtonMargin * scale;
        button.GetWorldCorners(corners);
        float width = corners[2].x - corners[0].x;

        Vector2 shift;
        if (panelRight + margin + width + margin <= Screen.width)
            // 右隣へ。下端をパネルの下端に揃える
            shift = new Vector2(panelRight + margin - corners[0].x, panelBottom - corners[0].y);
        else
        {
            float overlap = panelTop + margin - corners[0].y;
            if (overlap <= 0f) return;
            shift = new Vector2(0f, overlap);
        }
        ultimateButtonRect = button;
        ultimateButtonHome = button.anchoredPosition;
        button.anchoredPosition = ultimateButtonHome + shift / scale;
    }

    // ▼【修正】Unity は対戦が始まる前から裏で読み込まれていて、その間は画面（キャンバス）が隠れているため
    // 3×3ピクセルしかない。最初の対戦は開始の合図をこの隠れたまま受け取るので、その場で測った置き場所は
    // 正方形の画面のものになり、16:9で表示された時にはボタンが画面の下の外へ押し出されていた
    // （2戦目以降は、前の対戦の大きさが隠れている間も残っているので正しかった）。
    // 画面の大きさが変わったら測り直す。CanvasScaler が新しい大きさで縮尺を出し直すのは描画の直前なので、
    // 変わったフレームでは測らず、同じ大きさが2フレーム続いてから測る。
    void FollowScreenSizeForUltimateButton()
    {
        var size = new Vector2Int(Screen.width, Screen.height);
        bool settled = size == screenSizeLastFrame;
        screenSizeLastFrame = size;
        if (settled && size != ultimateButtonPlacedFor) PlaceUltimateButtonForSolo();
    }

    // ボタンはシーンに1つしか無く次の対戦へ持ち越されるので、1vs3以外へ戻る時に位置も必ず復帰させる。
    void RestoreUltimateButton()
    {
        if (ultimateButtonRect == null) return;
        ultimateButtonRect.anchoredPosition = ultimateButtonHome;
        ultimateButtonRect = null;
    }

    // 既存のPL1Bar〜PL4Barは1vs3の間だけ隠す。試合が終わったら必ず戻す（シーンは触らない）。
    void HideSceneHudBars()
    {
        hiddenSceneBars.Clear();
        if (hudCanvas == null) return;
        for (int slot = 1; slot <= 4; slot++)
        {
            var bar = hudCanvas.transform.Find("PL" + slot + "Bar");
            if (bar == null || !bar.gameObject.activeSelf) continue;
            bar.gameObject.SetActive(false);
            hiddenSceneBars.Add(bar.gameObject);
        }
    }

    // 実行時に作る文字は、すべてここで解決した1つのフォントに統一する。
    // TMPの既定フォント(LiberationSans)には日本語の字形が無く、フォールバックも未設定なので、
    // 借り先を見つけられないまま生成すると豆腐文字になる。シーンで実際に使われているものを探す。
    TMP_FontAsset FindHudFont()
    {
        if (hudFont != null) return hudFont;
        if (countdownText != null && countdownText.font != null) hudFont = countdownText.font;
        if (hudFont == null)
            foreach (var battle in swords.Values)
                if (battle.nameText != null && battle.nameText.font != null) { hudFont = battle.nameText.font; break; }
        // 最後の手段として、シーン上のどれでもいいので実際に使われているフォントを拾う
        if (hudFont == null)
            foreach (var text in FindObjectsByType<TextMeshProUGUI>(FindObjectsSortMode.None))
                if (text.font != null) { hudFont = text.font; break; }
        return hudFont;
    }

    void BuildBossPanel(SwordBattle boss, TMP_FontAsset font)
    {
        var panel = NewPanel("BossPanel", new Vector2(.5f, 1f), new Vector2(0, -bossPanelTop),
            bossPanelSize, bossPanelColor);
        // バーの幅はパネルの幅に追従させる。斜めの縁に文字やバーが乗り上げないよう左右を空ける。
        float inner = bossPanelSize.x - 40f - hudSlant;
        // 行の位置は上から順に積む。文字を大きくしても下の行が押し下がるだけで重ならない。
        float nameHeight = bossNameFontSize * 1.35f;
        float hpHeight = Mathf.Max(bossHpFontSize * 1.5f, 24f);
        float spHeight = Mathf.Max(bossSpFontSize * 1.4f, 20f);
        float y = -8f;
        var crown = NewLabel(panel, "Name", font, bossNameFontSize, TextAlignmentOptions.Center,
            new Vector2(0, y), new Vector2(inner, nameHeight));
        crown.color = new Color(.85f, .62f, 1f);
        y -= nameHeight + 6f;

        var hp = NewBar(panel, "Hp", new Vector2(0, y), new Vector2(inner, hpHeight),
            new Color(.85f, .16f, .16f), new Color(.10f, .10f, .12f, .9f));
        var hpText = NewLabel(panel, "HpText", font, bossHpFontSize, TextAlignmentOptions.Right,
            new Vector2(-12, y), new Vector2(inner - 20, hpHeight));
        y -= hpHeight + 8f;

        var sp = NewBar(panel, "Sp", new Vector2(0, y), new Vector2(inner, spHeight),
            new Color(.35f, .75f, 1f), new Color(.10f, .10f, .12f, .9f));
        var spText = NewLabel(panel, "SpText", font, bossSpFontSize, TextAlignmentOptions.Right,
            new Vector2(-12, y), new Vector2(inner - 20, spHeight));
        // パネルの高さは中身に合わせて伸ばす。指定値より中身が大きい時だけ広げる。
        panel.sizeDelta = new Vector2(bossPanelSize.x, Mathf.Max(bossPanelSize.y, -y + spHeight + 8f));
        // 100の位置に区切り線。ゲージが2段階（100＝通常必殺 / 200＝掌握斬）であることを示す。
        float tick = boss.maxSp > 0 ? boss.ultimateSp / boss.maxSp : .5f;
        var line = NewImage(sp.transform as RectTransform, "UltimateTick", new Color(1, 1, 1, .85f));
        line.rectTransform.anchorMin = new Vector2(tick, 0f);
        line.rectTransform.anchorMax = new Vector2(tick, 1f);
        line.rectTransform.sizeDelta = new Vector2(3, 0);
        line.rectTransform.anchoredPosition = Vector2.zero;

        boss.nameText = crown;
        boss.hpBar = hp.GetComponent<Slider>();
        boss.hpText = hpText;
        boss.spGaugeBar = sp.GetComponent<Slider>();
        boss.spText = spText;
        boss.delayHpBar = null;
        bossSpFill = sp.GetComponentsInChildren<Image>(true).FirstOrDefault(i => i.name == "Fill");
        boss.UpdateUI();
        crown.text = "\U0001F451 " + boss.swordName;
    }

    RectTransform BuildTrioPanel(SwordBattle battle, int slotIndex, int index, int count, TMP_FontAsset font)
    {
        float width = trioPanelSize.x, gap = trioPanelGap;
        float span = count * width + (count - 1) * gap;
        float x = -span / 2f + width / 2f + index * (width + gap);
        var panel = NewPanel("TrioPanel" + slotIndex, new Vector2(.5f, 0f), new Vector2(x, trioPanelBottom),
            trioPanelSize, trioPanelColor);
        float inner = width - 24f - hudSlant;
        // 行は上から順に積む。SPの行が増えた分はパネルの高さを伸ばして吸収するので、
        // 位置を決め打ちしていた頃のように下の行と重ならない。
        const float nameHeight = 26f, hpHeight = 24f, spHeight = 18f, stateHeight = 22f;
        float y = -8f;

        var name = NewLabel(panel, "Name", font, trioNameFontSize, TextAlignmentOptions.Left,
            new Vector2(hudSlant / 2f, y), new Vector2(inner, nameHeight));
        name.color = SwordBattle.PlayerColors[Mathf.Clamp(slotIndex, 0, 3)];
        y -= nameHeight + 8f;

        var hp = NewBar(panel, "Hp", new Vector2(0, y), new Vector2(inner, hpHeight),
            new Color(.3f, .8f, .35f), new Color(.10f, .10f, .12f, .9f));
        var hpText = NewLabel(panel, "HpText", font, trioValueFontSize, TextAlignmentOptions.Right,
            new Vector2(-14, y), new Vector2(inner - 16, hpHeight - 2));
        y -= hpHeight + 4f;

        // ▼【新規追加】トリオにもSPゲージを出す。誰がいつ必殺技を撃てるのかが見えないと
        // 3人で合わせようがないため。ボスのゲージ(2段階・青)と取り違えないよう色を分ける。
        var sp = NewBar(panel, "Sp", new Vector2(0, y), new Vector2(inner, spHeight),
            new Color(1f, .78f, .25f), new Color(.10f, .10f, .12f, .9f));
        var spText = NewLabel(panel, "SpText", font, trioValueFontSize - 2f, TextAlignmentOptions.Right,
            new Vector2(-14, y), new Vector2(inner - 16, spHeight));
        y -= spHeight + 4f;

        var state = NewLabel(panel, "State", font, trioValueFontSize, TextAlignmentOptions.Center,
            new Vector2(0, y), new Vector2(inner, stateHeight));
        state.color = new Color(.85f, .62f, 1f);
        soloHudStates[battle.PlayerId] = state;
        y -= stateHeight;

        // 中身が入りきる高さまで伸ばす。指定値より中身が大きい時だけ広げるのはボス枠と同じ作法。
        panel.sizeDelta = new Vector2(width, Mathf.Max(trioPanelSize.y, -y + 8f));

        battle.nameText = name; battle.hpBar = hp.GetComponent<Slider>(); battle.hpText = hpText;
        battle.spGaugeBar = sp.GetComponent<Slider>(); battle.spText = spText;
        battle.delayHpBar = null;
        battle.UpdateUI();
        name.text = (slotIndex + 1) + "P " + battle.swordName;
        return panel;
    }

    // 毎フレームの差分。自分がどれか、誰が掌握斬で固められているか、ボスが撃てる状態か。
    void UpdateSoloHud()
    {
        if (soloHudRoot == null) return;
        FollowScreenSizeForUltimateButton();
        foreach (var pair in soloHudStates)
        {
            var battle = swords.ContainsKey(pair.Key) ? swords[pair.Key] : null;
            float remaining = SuppressRemaining(pair.Key);
            pair.Value.text = battle == null || !battle.IsAlive ? "撃破"
                : remaining > 0f ? "操作不能 " + Mathf.CeilToInt(remaining)
                : pair.Key == config.localPlayerId ? "あなた" : string.Empty;
        }
        // ボスのゲージが満タン＝掌握斬が来る。トリオが散開を判断できるよう、全員の画面で点滅させる。
        if (bossSpFill == null || bossPlayerId == null || !swords.ContainsKey(bossPlayerId)) return;
        var boss = swords[bossPlayerId];
        bool ready = boss.IsAlive && boss.currentSp >= boss.maxSp;
        bossSpFill.color = ready
            ? Color.Lerp(new Color(.78f, .45f, 1f), Color.white, Mathf.PingPong(Time.unscaledTime * 3f, 1f))
            : new Color(.35f, .75f, 1f);
    }

    // ----- 以下は組み立て用の小道具 -----

    RectTransform NewPanel(string name, Vector2 anchor, Vector2 offset, Vector2 size, Color color)
    {
        var obj = new GameObject(name, typeof(RectTransform), typeof(Image));
        var rect = obj.GetComponent<RectTransform>();
        rect.SetParent(soloHudRoot.transform, false);
        rect.anchorMin = rect.anchorMax = anchor;
        rect.pivot = new Vector2(.5f, anchor.y);
        rect.sizeDelta = size;
        rect.anchoredPosition = offset;
        var image = obj.GetComponent<Image>();
        image.color = color;
        ApplySlant(image);
        return rect;
    }

    // 平行四辺形の画像をその場で作る。左右の端だけが斜めで、真ん中は真っ直ぐ。
    // 9スライス（border を左右だけ持たせる）にしてあるので、バーが伸び縮みしても
    // 斜めの角度は変わらず、真ん中だけが伸びる。
    Sprite SlantSprite()
    {
        if (slantSprite != null) return slantSprite;
        int slant = Mathf.Max(0, Mathf.RoundToInt(hudSlant));
        const int height = 64;
        int width = slant * 2 + 4;
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        texture.wrapMode = TextureWrapMode.Clamp;
        var pixels = new Color32[width * height];
        for (int y = 0; y < height; y++)
        {
            float t = (y + .5f) / height;
            float left = slant * t;
            float right = width - slant * (1f - t);
            for (int x = 0; x < width; x++)
            {
                // 斜めの縁が階段状にならないよう、1px ぶんでなめらかに抜く
                float cx = x + .5f;
                float coverage = Mathf.Clamp01(cx - left + .5f) * Mathf.Clamp01(right - cx + .5f);
                pixels[y * width + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(coverage * 255f));
            }
        }
        texture.SetPixels32(pixels);
        texture.Apply();
        slantSprite = Sprite.Create(texture, new Rect(0, 0, width, height), new Vector2(.5f, .5f), 100f,
            0, SpriteMeshType.FullRect, new Vector4(slant, 0, slant, 0));
        return slantSprite;
    }

    void ApplySlant(Image image)
    {
        if (hudSlant <= 0f) return;
        image.sprite = SlantSprite();
        image.type = Image.Type.Sliced;
        image.fillCenter = true;
    }

    static Image NewImage(RectTransform parent, string name, Color color)
    {
        var obj = new GameObject(name, typeof(RectTransform), typeof(Image));
        var rect = obj.GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero; rect.offsetMax = Vector2.zero;
        var image = obj.GetComponent<Image>();
        image.color = color;
        return image;
    }

    // 背景と塗りを持つスライダー。既存のHPバーと同じく SwordBattle.UpdateUI() が値を書き込む。
    GameObject NewBar(RectTransform parent, string name, Vector2 offset, Vector2 size, Color fill, Color back)
    {
        var obj = new GameObject(name, typeof(RectTransform), typeof(Slider));
        var rect = obj.GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = new Vector2(.5f, 1f);
        rect.pivot = new Vector2(.5f, 1f);
        rect.sizeDelta = size;
        rect.anchoredPosition = offset;
        var backgroundImage = NewImage(rect, "Background", back);
        var fillImage = NewImage(rect, "Fill", fill);
        ApplySlant(backgroundImage); ApplySlant(fillImage);
        var background = backgroundImage;
        var fillRect = fillImage.rectTransform;
        var slider = obj.GetComponent<Slider>();
        slider.transition = Selectable.Transition.None;
        slider.interactable = false;
        slider.targetGraphic = background;
        slider.fillRect = fillRect;
        slider.minValue = 0;
        return obj;
    }

    static TextMeshProUGUI NewLabel(RectTransform parent, string name, TMP_FontAsset font, float size,
        TextAlignmentOptions alignment, Vector2 offset, Vector2 rectSize)
    {
        var obj = new GameObject(name, typeof(RectTransform));
        var label = obj.AddComponent<TextMeshProUGUI>();
        var rect = label.rectTransform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = new Vector2(.5f, 1f);
        rect.pivot = new Vector2(.5f, 1f);
        rect.sizeDelta = rectSize;
        rect.anchoredPosition = offset;
        if (font != null) label.font = font;
        label.fontSize = size;
        label.alignment = alignment;
        label.color = Color.white;
        label.raycastTarget = false;
        return label;
    }

    // ターゲット選定と制圧の範囲判定で共通に使う名簿。
    // 陣営を渡すのは1vs3の時だけ。渡さなければ TargetCandidate は「1人が1チーム」として
    // スロット番号を陣営に使うので、従来どおり自分以外の全員が候補になる。
    TargetCandidate[] TargetCandidates()
    {
        return config.players.Select(p => soloModeActive
            ? new TargetCandidate(p.playerId, p.slotIndex, swords[p.playerId].transform.position.x,
                swords[p.playerId].transform.position.y, swords[p.playerId].IsAlive, p.team)
            : new TargetCandidate(p.playerId, p.slotIndex, swords[p.playerId].transform.position.x,
                swords[p.playerId].transform.position.y, swords[p.playerId].IsAlive)).ToArray();
    }

    // 制圧を受けている間はどの入力も通らない。ゲストも同じ判定を使えるよう、
    // 解ける時刻を両側で持っている。
    public bool IsSuppressed(string playerId)
    {
        float until;
        return playerId != null && suppressUntil.TryGetValue(playerId, out until) && Time.unscaledTime < until;
    }

    public float SuppressRemaining(string playerId)
    {
        float until;
        if (playerId == null || !suppressUntil.TryGetValue(playerId, out until)) return 0f;
        return Mathf.Max(0f, until - Time.unscaledTime);
    }

    // ▼【新規追加】NPCボスの判断用。いま掌握斬を撃ったら何人巻き込めるかを、ApplySuppress と同じ判定で数える。
    // 撃てるかどうか(SP・拘束など)はここでは見ない。それは SwordBattle.SuppressReady と ApplySuppress の役目。
    public int CountSuppressTargets(string bossId)
    {
        if (!soloModeActive || config.soloBuff == null || bossId == null || !swords.ContainsKey(bossId)) return 0;
        return SuppressTargetsAt(bossId, swords[bossId].currentCenterPosition).Length;
    }

    // 掌握斬の範囲判定。発動(ApplySuppress)とNPCの見積もり(CountSuppressTargets)で同じ式を使うための共通部分。
    // 別々に書くと、NPCが「巻き込める」と判断したのに実際は誰も捕まらない、といった食い違いが起きうる。
    string[] SuppressTargetsAt(string bossId, Vector3 centre)
    {
        return BattlePolicies.SuppressTargets(bossId, centre.x, centre.y,
            config.soloBuff.suppressRadius, TargetCandidates());
    }

    // ボスが制圧を撃った。範囲判定は発動の瞬間に一度だけ行い、以降どちらが動いても対象は変わらない。
    public void ApplySuppress(string bossId)
    {
        if (!IsHost || !IsPlaying || !soloModeActive || !swords.ContainsKey(bossId)) return;
        var boss = swords[bossId];
        bool isBoss = config.players.Any(p => p.playerId == bossId && p.team == BossTeam);
        if (!BattlePolicies.CanSuppress(boss.currentSp, boss.maxSp, IsPlaying, boss.IsAlive,
            boss.isDashing, IsSuppressed(bossId), isBoss)) return;

        var centre = boss.currentCenterPosition;
        var caught = SuppressTargetsAt(bossId, centre);
        boss.ConsumeSuppressSp();
        // カットインは技番号(dashType)の同期に乗るので、ここでHost側が立てれば全員の画面に出る
        boss.PlaySuppressCutin();
        float until = Time.unscaledTime + suppressDuration;
        foreach (var id in caught) suppressUntil[id] = until;
        // 輪は撃った場所に置いたままにする。判定が発動時の一度きりであることを見た目でも示すため。
        // ▼【変更】輪の表示(StartJudgmentVisual)はホストでもSYNCの再生(ApplySnapshotState)が judgmentSeq の増加を見て、
        // 表示用の位置に合わせて遅らせて出す。引き寄せの中心(judgmentCentre)は判定用なのでここで即座に決める
        judgmentCentre = centre;
        judgmentSeq++;
        judgmentSyncCentre = centre;
        RefreshSuppression();

        // ここから2段目。捕らえた相手を撃った場所へ引き寄せ、溜めが終わったら薙ぎ払う。
        judgmentTargets.Clear();
        judgmentTargets.AddRange(caught);
        IgnoreJudgmentCollisions(bossId, caught);
        judgmentPullPaths.Clear();
        foreach (var id in caught)
        {
            if (!bodies.ContainsKey(id)) continue;
            Vector2 from = bodies[id].position;
            Vector2 outward = from - (Vector2)centre;
            if (outward.sqrMagnitude < 0.0001f) outward = Vector2.up;
            // すでに止める位置より内側にいる相手は、その場から動かさない
            float radius = Mathf.Min(judgmentGatherRadius, outward.magnitude);
            judgmentPullPaths[id] = (from, (Vector2)centre + outward.normalized * radius);
        }
        judgmentCentre = centre;
        judgmentHoldAt = Time.unscaledTime + judgmentPullSeconds;
        judgmentStrikeAt = judgmentHoldAt + judgmentHoldSeconds;
        judgmentHoldStarted = false;
        // 範囲に誰もいなくても技は最後まで出す（その場で吸引・溜め・空振りの一回転）。
        // ボスが止まっている時間を、当たったかどうかで変えないため
        judgmentPending = true;
        judgmentRooted = true;
        judgmentRootPosition = bodies.ContainsKey(bossId) ? bodies[bossId].position : (Vector2)centre;
    }

    // 掌握の2段目。吸引中は毎ステップ力を加え、溜め（スロー）で漂わせ、溜めが終わった瞬間に一度だけ斬る。
    // Physics2D.Simulate の前に呼ぶこと。QueueHit で積んだダメージは、そのステップの
    // rules.ResolveStep() でまとめて裁定される。
    void UpdateJudgment()
    {
        if (judgmentSweeping && Time.unscaledTime >= judgmentSweepDeadline) EndJudgment();
        if (!judgmentPending) return;
        var buff = config.soloBuff;
        if (Time.unscaledTime >= judgmentHoldAt && Time.unscaledTime < judgmentStrikeAt)
        {
            // 溜め：入った瞬間に一度だけ、吸い込まれた相手の速さ・回転を落とす（ボスは HoldBossInPlace で止めてある）。
            // 毎ステップ掛けると数ステップで止まりきってしまうので、一度落としたらそのまま漂わせる
            // （重力は吸引の時から切ったままなので、落ちずにゆっくり流れ続ける＝スローに見える）。
            if (!judgmentHoldStarted)
            {
                judgmentHoldStarted = true;
                foreach (var id in judgmentTargets)
                    if (bodies.ContainsKey(id) && swords[id].IsAlive) SlowBody(bodies[id], judgmentHoldSlow);
            }
            return;
        }
        if (Time.unscaledTime < judgmentHoldAt)
        {
            // ボスは渦の要として撃った場所に留まる（位置は HoldBossInPlace が毎ステップ固定する）。
            // 重力も切っておく。固定していても、重力が残っていると毎ステップ落ちかけては戻されて震えるため
            if (bossPlayerId != null && bodies.ContainsKey(bossPlayerId) && swords[bossPlayerId].IsAlive)
            {
                var bossRb = bodies[bossPlayerId];
                if (!judgmentGravity.ContainsKey(bossPlayerId))
                { judgmentGravity[bossPlayerId] = bossRb.gravityScale; bossRb.gravityScale = 0f; }
            }
            foreach (var id in judgmentTargets)
            {
                if (!bodies.ContainsKey(id) || !swords[id].IsAlive) continue;
                var rb = bodies[id];
                // 吸引中だけ重力を切る。剣モードで落下と綱引きになると「吸われている」ではなく
                // 「落ちている」ように見えてしまうため。元の値は覚えておいて薙ぎ払いの時に戻す。
                if (!judgmentGravity.ContainsKey(id)) { judgmentGravity[id] = rb.gravityScale; rb.gravityScale = 0f; }
                if (!judgmentPullPaths.TryGetValue(id, out var path)) continue;
                // 道筋の上で「今いるべき場所」へ、このステップでちょうど届く速さを与える。
                // 位置を直接書き換えると衝突を無視してすり抜けるので、速さで動かして物理に任せる
                float t = Mathf.Clamp01(1f - (judgmentHoldAt - Time.unscaledTime) / judgmentPullSeconds);
                Vector2 desired = Vector2.Lerp(path.from, path.to, HeavyEase(t, judgmentPullHeaviness));
                // 何かに引っかかって遅れた時に、追いつこうとして急に飛んでいかないよう速さに上限を設ける
                rb.linearVelocity = Vector2.ClampMagnitude((desired - rb.position) / Time.fixedDeltaTime, JudgmentPullMaxSpeed);
                // 引きずられながら、ゆっくり回る（引き寄せが進むほど少し速く）
                rb.angularVelocity = judgmentPullTumble * (0.4f + 0.6f * t);
            }
            return;
        }

        judgmentPending = false;
        // 溜めの途中でボスが倒れていたら斬撃は出ない。拘束だけが残る
        if (bossPlayerId == null || !swords.ContainsKey(bossPlayerId) || !swords[bossPlayerId].IsAlive)
        {
            EndJudgment();
            judgmentTargets.Clear();
            return;
        }
        var attacker = swords[bossPlayerId];
        // ボスの重力は薙ぎ払い側（JudgmentSweepRoutine）が預かり直すので、先に元へ戻しておく。
        // 相手の重力は切ったまま、斬られた瞬間に1人ずつ戻す（それまでは宙に浮いたまま待たせる）
        RestoreGravity(bossPlayerId);
        int damage = Mathf.Max(1, Mathf.RoundToInt(attacker.attack * buff.judgmentDamageMultiplier));
        var victims = judgmentTargets.Where(id => swords.ContainsKey(id)).Select(id => swords[id]).ToList();
        judgmentTargets.Clear();
        var motion = new SwordBattle.JudgmentSweepMotion
        {
            windupSeconds = judgmentSweepWindupSeconds,
            windupAngle = judgmentSweepWindupAngle,
            spinSpeed = judgmentSweepSpin,
            lingerSeconds = judgmentSweepLingerSeconds,
        };
        judgmentSweeping = true;
        // 撃破の一時停止などで少し延びても足りるよう、余裕を持たせる
        judgmentSweepDeadline = Time.unscaledTime + JudgmentSweepTotalSeconds + 1f;
        // ボスの剣がその場で一回転し、刀身が通り過ぎた相手から順に斬る。
        // 位置・回転・大きさは同期に乗るのでゲストにも見える。
        attacker.BeginJudgmentSweep(motion, victims, victim => JudgmentHit(attacker, victim, damage), EndJudgment);
    }

    // 掌握の後始末。重力と当たり判定を元に戻す。薙ぎ払いが終わった時のほか、溜めの途中でボスが倒れた時・
    // 薙ぎ払いが中断されて期限を過ぎた時・試合が終わった時にも呼ぶ（何度呼んでも安全）
    void EndJudgment()
    {
        judgmentSweeping = false;
        judgmentPullPaths.Clear();
        judgmentRooted = false;
        RestoreJudgmentGravity();
        RestoreJudgmentCollisions();
    }

    // 掌握斬の発動中、ボスを撃った場所に留める。物理を進める前に毎ステップ呼ぶ。
    // 位置だけを固定し、回転は止めない（薙ぎ払いの一回転は JudgmentSweepRoutine が回す）。
    // 吸引・溜めの間は回転も止めて、構えたまま動かないようにする。
    void HoldBossInPlace()
    {
        if (!judgmentRooted || bossPlayerId == null || !bodies.ContainsKey(bossPlayerId)) return;
        if (!swords[bossPlayerId].IsAlive) { judgmentRooted = false; return; }
        var rb = bodies[bossPlayerId];
        rb.position = judgmentRootPosition;
        rb.linearVelocity = Vector2.zero;
        if (!judgmentSweeping) rb.angularVelocity = 0f;
    }

    // 掌握斬の発動中のボスか。移動・必殺技の入力を受け付けないために SwordBattle から見る
    public bool IsRooted(string playerId)
    {
        return judgmentRooted && playerId != null && playerId == bossPlayerId;
    }

    void IgnoreJudgmentCollisions(string bossId, IEnumerable<string> targetIds)
    {
        RestoreJudgmentCollisions();
        if (bossId == null || !swords.ContainsKey(bossId)) return;
        var bossColliders = swords[bossId].GetComponentsInChildren<Collider2D>(true);
        foreach (var id in targetIds)
        {
            if (id == null || !swords.ContainsKey(id)) continue;
            foreach (var theirs in swords[id].GetComponentsInChildren<Collider2D>(true))
                foreach (var own in bossColliders)
                {
                    Physics2D.IgnoreCollision(own, theirs, true);
                    judgmentIgnoredContacts.Add((own, theirs));
                }
        }
    }

    void RestoreJudgmentCollisions()
    {
        foreach (var pair in judgmentIgnoredContacts)
            if (pair.boss != null && pair.target != null) Physics2D.IgnoreCollision(pair.boss, pair.target, false);
        judgmentIgnoredContacts.Clear();
    }

    // 薙ぎ払いの刀身が相手を通り過ぎた瞬間。ダメージを積んで、外へ弾き飛ばす。
    // コルーチン（Update側）から呼ばれるが、QueueHit は次の物理ステップの裁定にまとめて乗るので問題ない
    void JudgmentHit(SwordBattle attacker, SwordBattle victim, int damage)
    {
        string id = victim.PlayerId;
        RestoreGravity(id);
        if (!IsPlaying || !bodies.ContainsKey(id) || !victim.IsAlive || !attacker.IsAlive) return;
        QueueHit(attacker, victim, damage, victim.currentCenterPosition);
        var rb = bodies[id];
        Vector2 outward = rb.position - (Vector2)attacker.transform.position;
        if (outward.sqrMagnitude < 0.01f) outward = Vector2.up;
        rb.AddForce(outward.normalized * (config.soloBuff.judgmentKnockback * rb.mass), ForceMode2D.Impulse);
        TriggerShake(0.2f, judgmentHitShake);
    }

    // 重い物を引きずる動き。出だしは重さ(heaviness)ぶんゆっくりで、終わりはなめらかに止まる。
    // heaviness=1 でただのなめらかな加減速（smoothstep）
    const float JudgmentPullMaxSpeed = 25f;

    static float HeavyEase(float t, float heaviness)
    {
        float k = Mathf.Pow(Mathf.Clamp01(t), heaviness);
        return k * k * (3f - 2f * k);
    }

    static void SlowBody(Rigidbody2D rb, float rate)
    {
        rb.linearVelocity *= rate;
        rb.angularVelocity *= rate;
    }

    // 輪の演出（すぼまる → 脈打つ → 炸裂）の起点。溜め時間は全員が同じ soloBuff を持っているので、
    // Hostとゲストで同じ時間割になり、専用の同期項目を足さずに揃う。
    void StartJudgmentVisual(Vector3 centre)
    {
        judgmentCentre = centre;
        judgmentVisualStart = Time.unscaledTime;
    }

    // 独楽の自動追尾を止めるためのフラグを配る。剣モードでは入力が通らないだけで足りるが、
    // 独楽は操作なしでも敵へ向かい続けるので、追尾力も切らないと拘束にならない。
    void RefreshSuppression()
    {
        foreach (var pair in swords)
        {
            var controller = pair.Value.GetComponent<SwordController>();
            if (controller != null) controller.suppressed = IsSuppressed(pair.Key);
        }
    }

    // HP以外のボス強化。SPゲージは最大200になるが、通常必殺技のラインは全員共通の100のまま
    // (ultimateSpは触らない)。溜まる速さだけを上げて、2段階目の制圧まで届くようにする。
    void ApplyBossBuff(SwordBattle battle)
    {
        var buff = config.soloBuff;
        battle.attack = Mathf.Max(1, Mathf.RoundToInt(battle.attack * buff.attackMultiplier));
        battle.maxSp = buff.maxSp;
        battle.passiveSpFill *= buff.spGainMultiplier;
        battle.damageSpMultiplier *= buff.spGainMultiplier;
        // 見た目と当たり判定を一回り大きくする。ConfigureMultiplayerが素の大きさを
        // 記録した後に呼ばれるので、ここで掛ければ以降の復帰処理にも引き継がれる。
        battle.ApplyBaseScale(buff.scaleMultiplier);
        // 柄の必殺技の倍率は、ボスだけ技ごとに差し替える。送られてこない・使えない値の時はシーンの剣の倍率のまま
        var skill = buff.bossSkill;
        if (skill != null)
        {
            if (IsUsableMultiplier(skill.spinDash)) battle.spinDashDamageMultiplier = skill.spinDash;
            if (IsUsableMultiplier(skill.giantSpin)) battle.giantSpinDamageMultiplier = skill.giantSpin;
            if (IsUsableMultiplier(skill.clone)) battle.cloneDamageMultiplier = skill.clone;
            if (IsUsableMultiplier(skill.shieldReflect)) battle.shieldOrbReflectOverride = skill.shieldReflect;
        }
        // 巨大回転斬の巨大化はボスだけ別の倍率にする。巨大化を動かすのはホストで、大きさは同期でゲストに届く。
        // 「届く範囲の円」は今の剣の大きさから測るので、倍率を変えても全員の画面で自動的に合う
        battle.giantSpinScale = bossGiantSpinScale;
    }

    // ボスのHPは倍率ぶん増える。MatchRulesへ渡す値と、Unity側のmaxHp(=HPバーの上限)を
    // 必ず同じ計算で出すこと。片方だけ強化するとHPバーが頭打ちになって嘘の数値を表示する。
    // ※ ロビーの表示用に、同じ式を JS 側（src/network/HostRoom.js の bossStats）でも持っている。
    //    ここ・ApplyBossBuff の攻撃の式・MaxHitPoints を変えたら、あちらも合わせること。
    int BuffedHp(MultiplayerPlayerConfig player, int hp)
    {
        if (!IsBoss(player)) return hp;
        return Mathf.Clamp(Mathf.RoundToInt(hp * config.soloBuff.hpMultiplier), 1, MatchRules.MaxHitPoints);
    }

    void CreateSword(MultiplayerPlayerConfig player, GameObject template, float bladeWidth, float maxBladeLength, Vector3 spawnPosition)
    {
        var obj = Instantiate(template, arena.transform);
        obj.name = "Sword_" + player.playerId;
        obj.transform.position = spawnPosition;
        obj.transform.rotation = Quaternion.identity;
        var battle = obj.GetComponent<SwordBattle>();
        battle.frameImage = null; // PL{n}Bar側に対応する枠要素が無いため配線しない
        WireHudBar(battle, player.slotIndex);
        // ▼ 必殺技ボタンはPL1用の1つだけを全プレイヤーで共有する。実際に見える/押せるのは
        // isLocalControlledなインスタンスだけなので（TryUltimate側でガード済み）、これで問題ない
        battle.specialAttackButton = hudCanvas != null
            ? hudCanvas.transform.Find("SpecialAttackButtonPL1")?.GetComponent<Button>() : null;
        battle.playerNumber = player.slotIndex + 1;
        battle.ConfigureMultiplayer(this, player.playerId);
        var controller = obj.GetComponent<SwordController>();
        controller.multiplayer = this;
        controller.isLocalControlled = player.playerId == config.localPlayerId;
        // 自分の剣の真上に、どれが自分か分かる逆三角を出す（剣が消えれば一緒に消える）
        if (controller.isLocalControlled) OwnSwordMarker.Attach(battle);
        var rb = obj.GetComponent<Rigidbody2D>();
        rb.simulated = false;
        rb.bodyType = IsHost ? RigidbodyType2D.Dynamic : RigidbodyType2D.Kinematic;
        var blade = obj.transform.Find("Blade");
        // ▼ 柄(Handle-A)はテンプレート側のSwordController.handleObjectが誤って別の剣の柄を参照して
        // いることがある。参照先がテンプレートの階層の外にあると、Unityは複製(Instantiate)時にこの
        // 参照を複製先へ付け替えないため、そのままだと全プレイヤーが同じ1つの(誤った)柄オブジェクトを
        // 共有してしまう。ResolveOwnHandle()が複製した自分自身の子から名前で探し直すことで、
        // Inspectorの配線ミスに関わらず必ず「自分の」柄を使うようにする
        controller.ResolveOwnHandle();
        // ▼【調査用ログ】実機のクライアント側だけ柄が透明/非表示になる不具合を追うための診断ログ
        Debug.Log($"🗡️ CreateSword: playerId={player.playerId}, IsHost={IsHost}, " +
            $"isLocalControlled={controller.isLocalControlled}, resolvedHandle={(controller.handleObject != null ? controller.handleObject.name + "(id=" + controller.handleObject.GetInstanceID() + ")" : "null")}");
        // ▼【修正】SceneController側の3・4人目動的生成(CreateDynamicPlayerSword)と同じく、
        // テンプレートに既にSwordGeneratorが付いていればそれを再利用する（無条件AddComponentは二重生成の恐れがあった）
        var generator = obj.GetComponent<SwordGenerator>();
        if (generator == null) generator = obj.AddComponent<SwordGenerator>();
        generator.generateOnStart = false;
        generator.targetBladeWidth = bladeWidth;
        generator.maxBladeLength = maxBladeLength;
        generator.targetSpriteRenderer = blade.GetComponent<SpriteRenderer>();
        generator.bladeCollider = blade.GetComponent<PolygonCollider2D>();
        generator.swordRigidbody = rb;
        generator.swordBattle = battle;
        generator.handleObject = controller.handleObject;
        // ▼【新規追加】SwordGeneratorは複製元に常設されておらずAddComponentされる(=Inspectorの値を
        // 持てない)ため、常設されているSwordController側に設定した柄の画像をここでコピーする
        generator.handleSprite0 = controller.handleSprite0;
        generator.handleSprite1 = controller.handleSprite1;
        generator.handleSprite2 = controller.handleSprite2;
        generator.handleSprite3 = controller.handleSprite3;
        // ボスはHPだけ生成前に差し替える。SwordGeneratorがそのままHPとmaxHpに使うので、
        // MatchRulesへ渡した値と一致し、HPバーの上限も強化後の値になる。
        generator.GenerateSwordFromJson(JsonUtility.ToJson(BuffedSwordData(player)));
        if (!generator.LastGenerationSucceeded) throw new InvalidOperationException("Could not generate player sword.");
        // 残りの強化は生成後に掛ける。攻撃力はSwordGeneratorが1〜100を10〜90へ変換した後の
        // 実数値に掛けたいので、変換前の素の値をいじってはいけない。
        if (IsBoss(player)) ApplyBossBuff(battle);
        // ▼【新規追加】NPCボスの入力はホストだけが作る。ゲストのNPCの剣はSYNCで動くだけなので頭脳は要らない。
        // 剣はarenaの子なので、試合の後始末(StopCurrent)で剣ごと破棄され、頭脳の後始末は不要
        if (IsHost && player.isNpc) obj.AddComponent<BossNpcBrain>().Init(this, battle);
        controller.ApplyPhysicsMode();
        swords.Add(player.playerId, battle); bodies.Add(player.playerId, rb);
        sequences[player.playerId] = 0; inputTimes[player.playerId] = -100;
        targets[player.playerId] = null;
        // ▼【新規追加】残機モードなら、開始時点で「まだ使っていない残りの剣」をHPパネルに表示する
        if (livesModeActive) battle.UpdateReserveSwordIcons(GetReserveSprites(player.playerId));
        obj.SetActive(true);
    }

    // ▼【新規追加】あるプレイヤーの手持ちの剣を「現在装備中の剣から始めて、配列の並び順で一巡する」順序に
    // 並べ、空きスロット(isEmpty)を除いたリストを返す。1本・2本しか持っていない場合はその本数分だけになる
    // (呼び出し側は必ずCount>=1として扱ってよい)。swords[]が送られてこなかった場合は、SwordDataの
    // 単一ステータスだけを1本分のリストとして返す
    static List<SwordSlotData> BuildOwnedSwords(SwordData swordData)
    {
        var owned = new List<SwordSlotData>();
        if (swordData.swords != null && swordData.swords.Length > 0)
        {
            var slots = swordData.swords;
            int n = slots.Length;
            int start = Mathf.Clamp(swordData.equippedIndex, 0, n - 1);
            for (int i = 0; i < n; i++)
            {
                var slot = slots[(start + i) % n];
                if (slot != null && !slot.isEmpty) owned.Add(slot);
            }
        }
        if (owned.Count == 0)
        {
            owned.Add(new SwordSlotData { name = swordData.name, attack = swordData.attack, weight = swordData.weight,
                hp = swordData.hp, imageStr = swordData.imageStr, hiltType = swordData.hiltType, isEmpty = false });
        }
        return owned;
    }

    // ▼【新規追加】残機モード：剣が壊れて待ち時間が明け、次の剣に持ち替わった時に、見た目(刀身の再生成)・
    // 位置(スポーン地点へ復帰)・操作可否を復元する。Host/Client双方から同じ手順で呼べる
    // (ネットワーク送信は行わないため、Hostが自分のFixedUpdateから、Clientが自分のSyncMultiplayerから
    // それぞれ独立に呼んでも結果が一致する)。
    // 壊れた剣のやられ演出は、壊れた時点でHPが0になった剣自身が撃破と同じ流れで済ませている
    void ReviveForNextLife(string playerId, int lifeIndex)
    {
        if (!swords.TryGetValue(playerId, out var battle) || battle == null ||
            !ownedSwordsByPlayer.TryGetValue(playerId, out var lives) || lifeIndex < 0 || lifeIndex >= lives.Count) return;
        var slot = lives[lifeIndex];
        // ゲストが通信の都合でHP0の同期を受け取れず、壊れた剣をまだ倒していないまま持ち替えが届いた時だけ、
        // 壊れた剣の見た目を写した抜け殻をその場に残してやられ演出をさせる（本物はこの後すぐ出現位置へ移る）
        // 場外へ落ちた剣は抜け殻を残さない（画面の外にあり、カメラを下へ引っ張ってしまうため）
        if (!battle.IsDead && !IsBelowStage(battle)) DefeatGhost.Spawn(battle, this);
        battle.ReviveFromDefeat();
        if (spawnPositionByPlayer.TryGetValue(playerId, out var spawn))
        {
            battle.transform.position = spawn;
            battle.transform.rotation = Quaternion.identity;
        }
        if (bodies.TryGetValue(playerId, out var rb)) { rb.linearVelocity = Vector2.zero; rb.angularVelocity = 0; }
        var controllerComp = battle.GetComponent<SwordController>();
        if (controllerComp != null)
        {
            controllerComp.isLocalControlled = config != null && playerId == config.localPlayerId;
            controllerComp.ApplyPhysicsMode();
        }
        var generator = battle.GetComponent<SwordGenerator>();
        if (generator != null)
        {
            var nextSword = new SwordData { name = slot.name, attack = slot.attack, weight = slot.weight,
                hp = slot.hp, imageStr = slot.imageStr, hiltType = slot.hiltType };
            generator.GenerateSwordFromJson(JsonUtility.ToJson(nextSword));
        }
        // ▼【新規追加】持ち替え後、HPパネルの「あと何本あるか」アイコンも更新する。
        // 使ったアイコンを墨の線で消してから並びを更新する
        battle.CrossOutReserveIcon(() => { if (battle != null) battle.UpdateReserveSwordIcons(GetReserveSprites(playerId)); });
    }

    // ▼【新規追加】シーンに元々あるPL{n}Bar（HP赤/緑二重ゲージ・名前・SPバー）の実要素を、
    // slotIndexに対応するプレイヤーのSwordBattleへ配線する。BuildHud()で簡易HUDを作り直す必要が無くなり、
    // SwordBattle.Update()/UpdateUI()が既に持っているダメージプレビュー(赤/緑ゲージ)等の作り込みがそのまま使える。
    // 「Player2」系の子オブジェクト名だけ"Playe2"という表記揺れがあるため、接尾辞一致で探す
    void WireHudBar(SwordBattle battle, int slotIndex)
    {
        battle.hpBar = null; battle.delayHpBar = null; battle.nameText = null; battle.hpText = null;
        battle.spGaugeBar = null; battle.spText = null;
        Transform bar = hudCanvas != null ? hudCanvas.transform.Find("PL" + (slotIndex + 1) + "Bar") : null;
        if (bar == null) return;

        Transform green = FindChildEndingWith(bar, "HPBarGreen");
        Transform red = FindChildEndingWith(bar, "HPBarRed");
        Transform sp = FindChildEndingWith(bar, "SPBar");
        if (green != null)
        {
            battle.hpBar = green.GetComponent<Slider>();
            battle.hpText = green.Find("HPText (TMP)")?.GetComponent<TextMeshProUGUI>();
            battle.nameText = green.Find("NameText (TMP)")?.GetComponent<TextMeshProUGUI>();
        }
        if (red != null) battle.delayHpBar = red.GetComponent<Slider>();
        if (sp != null)
        {
            battle.spGaugeBar = sp.GetComponent<Slider>();
            battle.spText = sp.Find("SPText (TMP)")?.GetComponent<TextMeshProUGUI>();
        }
        // ▼【新規追加】残機モード：HPパネルの右下に「あと何本あるか」の小さいアイコンを並べる枠を
        // 実行時に生成する(シーン側の手動配置は不要)
        battle.reserveSwordIcons = CreateReserveSwordIcons(bar);
    }

    static Transform FindChildEndingWith(Transform parent, string suffix)
    {
        foreach (Transform child in parent)
            if (child.name.EndsWith(suffix)) return child;
        return null;
    }

    // ▼【新規追加】残機モードで手持ちの剣の枚数分だけ、PL{n}Barの右下隅に小さいアイコンを並べる。
    // 本数が3を超えることは無い(=残りは最大2)想定だが、余分に確保しても表示側で自動的に隠れる。
    // PL{n}Bar自体は対戦をまたいで常設されたUIなので、再戦時に重複生成しないよう名前で既存のものを再利用する
    const int MaxReserveIcons = 2;
    static Image[] CreateReserveSwordIcons(Transform bar)
    {
        var icons = new Image[MaxReserveIcons];
        for (int i = 0; i < MaxReserveIcons; i++)
        {
            string name = "ReserveSwordIcon" + i;
            var existing = bar.Find(name);
            GameObject iconObj;
            if (existing != null)
            {
                iconObj = existing.gameObject;
            }
            else
            {
                iconObj = new GameObject(name, typeof(RectTransform), typeof(Image));
                iconObj.transform.SetParent(bar, false);
                var rt = iconObj.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(1, 0);
                rt.anchorMax = new Vector2(1, 0);
                rt.pivot = new Vector2(1, 0);
                rt.sizeDelta = new Vector2(22, 22);
                // 右下隅を基準に、0番目(次に使う剣)を一番右、以降は左に並べる
                rt.anchoredPosition = new Vector2(-4 - i * 26, 4);
            }
            var img = iconObj.GetComponent<Image>();
            if (img == null) img = iconObj.AddComponent<Image>();
            img.preserveAspect = true;
            iconObj.SetActive(false);
            icons[i] = img;
        }
        return icons;
    }

    // ▼【新規追加】残機モード：あるプレイヤーの「今使っている剣を除いた、まだ使っていない手持ちの剣」の
    // 画像をSpriteの配列で返す(順番=次に使う順)。HPパネルのアイコン表示に使う
    Sprite[] GetReserveSprites(string playerId)
    {
        if (!ownedSwordsByPlayer.TryGetValue(playerId, out var lives)) return Array.Empty<Sprite>();
        int current = GetCurrentLifeIndex(playerId);
        var result = new List<Sprite>();
        for (int i = current + 1; i < lives.Count; i++)
        {
            var sprite = GetLifeSprite(playerId, i);
            if (sprite != null) result.Add(sprite);
        }
        return result.ToArray();
    }


    IEnumerator CompleteInitialization()
    {
        // Wait for deferred collider replacement and all cloned component Starts.
        yield return null;
        Physics2D.SyncTransforms();
        foreach (var rb in bodies.Values) rb.simulated = false;
        // 当たり判定ができてから測って並べる（物理が動き出すのは BeginMultiplayer から）
        SpreadTrioApart();
        UpdateTargets(true);
        Emit("INITIALIZED", new MultiplayerCommand { matchId = config.matchId });
    }

    [UnityEngine.Scripting.Preserve]
    public void BeginMultiplayer(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerCommand>(json);
        if (!Matches(msg) || !IsHost || phase != "LOADING") return;
        phase = "COUNTDOWN"; countdownEnd = Time.unscaledTime + 3;
        // ▼【修正】ローカルは剣・独楽ともに配置直後から物理演算が動いており、独楽はカウントダウン中も
        // その場で回り続け、剣は重力で沈む。以前はPLAYINGになるまで物理を凍結しており、
        // マルチプレイだけカウントダウン中は完全に静止して見えていた
        foreach (var rb in bodies.Values) rb.simulated = true;
    }

    void Update()
    {
        if (config == null) return;
        UpdateCountdownUi();
        UpdateSuppressLabels();
        UpdateSuppressRange();
        UpdateSoloHud();
        if (IsHost && phase == "COUNTDOWN" && Time.unscaledTime >= countdownEnd)
        {
            phase = "PLAYING"; SwordBattle.isRoundStarted = true;
            Emit("PLAYING", new MultiplayerCommand { matchId = config.matchId });
        }
        // ▼【変更】SYNCの送信は FixedUpdate(物理を進めた直後)へ移した(MaybeEmitSync)。
        // ただしカットインやヒットストップで Time.timeScale が下がると FixedUpdate がほとんど来なくなり(0.05倍なら0.4秒に1回)、
        // 技の番号やカウントダウンの同期まで止まってしまう。物理が止まっている間はここから送る(位置は止まったままなので時刻のずれは問題にならない)
        // 画面の更新が遅い端末(20fpsなど)でも、物理が動いている限りここからは送らない(時刻が物理の状態とずれるため)
        if (IsHost && IsSimulating && RealNow - lastSyncLocal >= MaxSendGap + 0.02f && RealNow - lastPhysicsStep >= 0.06f)
        {
            // 物理が止まっていて剣も動かないので、時計は今の時刻まで進めてよい
            syncClock = Mathf.Max(syncClock, RealNow);
            EmitSync();
        }
        if (IsHost && IsSimulating) UpdateCommonDelay();
        if (!IsHost && IsSimulating && Time.unscaledTime >= nextDelayReport && playback.Count > 0)
        {
            nextDelayReport = Time.unscaledTime + DelayReportInterval;
            Emit("DELAY", new MultiplayerDelay { matchId = config.matchId, delay = Mathf.Clamp(playback.NeededDelay, 0f, 1f) });
        }
        // ▼【変更】ゲストの位置の追従(毎フレーム最新の位置へ寄せる)はやめた。ホスト・ゲストとも PlaybackLateUpdate が
        // ため込んだSYNCの間を補間して表示する(SyncPlayback)
    }

    // ▼【新規追加】物理を進めた直後に呼ぶ。約30回/秒の間隔でSYNCを送る。
    // 以前は Update(画面の更新、60fps前後)で送っていたが、物理は50回/秒で進むため、送る間隔(約33ms)の間に
    // 物理が1回進む時と2回進む時が混ざる。それを等間隔の時刻で補間すると、剣が「速い・速い・遅い」を1秒に10回繰り返して
    // カクついて見えていた。物理を進めた瞬間に、その物理の時刻を付けて送れば、補間した速さが本当の速さと一致する
    void MaybeEmitSync()
    {
        float now = syncClock;
        if (now + 0.001f < nextSync) return;
        // 送る時刻の目安は等間隔に積み上げる(50回/秒なら毎回、30回/秒なら物理の刻みに合わせて 20ms / 40ms が交互)。大きく遅れた時だけ今から数え直す
        nextSync = nextSync <= 0f || now - nextSync > 0.2f ? now + SyncInterval : nextSync + SyncInterval;
        EmitSync();
    }

    const float SyncClockMaxLag = 0.035f;

    // ▼【新規追加】物理を1回進めた直後に呼ぶ(ホスト)。SYNCの時計(syncClock)を、その1回が実時間で何秒分かだけ進める
    void AdvanceSyncClock()
    {
        float real = RealNow;
        lastPhysicsStep = real;
        if (syncClock < 0f) { syncClock = real; return; }
        float step = Time.fixedDeltaTime / Mathf.Max(Time.timeScale, 0.0001f);
        // 通常は、物理の刻みと画面の更新のずれで実時間より最大20msほど遅れるだけ。スローの切り替わりの前後では、
        // 1回分の実時間を正しく見積もれずに大きく遅れることがあるので、遅れが SyncClockMaxLag を超えたらそこまで追いつかせる
        // (取り戻さないと遅れたまま進み、ゲストには毎回「遅れて届いた」ように見えてしまう)
        syncClock = Mathf.Clamp(syncClock + step, real - SyncClockMaxLag, real);
    }

    float SyncInterval => 1f / Mathf.Clamp(syncPerSecond, 10, 50);
    // 送る間隔の最大。物理の刻み(20ms)の上でしか送れないので、目安の間隔を刻みの倍数に切り上げた値になる
    float MaxSendGap => Mathf.Ceil(SyncInterval / Time.fixedDeltaTime - 0.001f) * Time.fixedDeltaTime;

    // ▼【新規追加】ホスト：全ゲストの必要値の最大を、下限と上限の間に収めて全員共通の遅延にする。
    // 上げる時はすぐ(表示が止まるのを防ぐのが先)。下げる時は、下げてよい状態が DelayLowerWait 秒続いてから、1秒に10msずつ
    // (遅延がふらふら変わらないように)。知らせが途絶えたゲスト(切断など)は DelayReportExpiry 秒で数えなくなる
    void UpdateCommonDelay()
    {
        float now = Time.unscaledTime;
        float min = Mathf.Max(minDisplayDelaySeconds, MaxSendGap + 0.01f), max = Mathf.Max(min, maxDisplayDelaySeconds);
        float target = min;
        foreach (var entry in guestDelays.Values)
            if (now - entry.at <= DelayReportExpiry) target = Mathf.Max(target, entry.delay);
        target = Mathf.Clamp(target, min, max);
        if (target >= playback.Delay) { playback.Delay = target; delayLowerSince = -1f; return; }
        if (delayLowerSince < 0f) { delayLowerSince = now; return; }
        if (now - delayLowerSince < DelayLowerWait) return;
        playback.Delay = Mathf.Max(target, playback.Delay - DelayLowerRate * Time.unscaledDeltaTime);
    }

    // ▼【新規追加】ホスト：ゲストが測った必要値を受け取る(React の RoomSession が、送ってきた接続から playerId を付けて渡す)
    [UnityEngine.Scripting.Preserve]
    public void SetGuestDelay(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerDelay>(json);
        if (config == null || !IsHost || msg == null || msg.matchId != config.matchId || msg.playerId == null ||
            !swords.ContainsKey(msg.playerId) || float.IsNaN(msg.delay) || msg.delay < 0f) return;
        guestDelays[msg.playerId] = (Mathf.Min(msg.delay, 1f), Time.unscaledTime);
    }

    // ▼【新規追加】SYNCをゲストへ送ると同時に、ホスト自身の再生の時計(SyncPlayback)にも同じものをため込む
    void EmitSync()
    {
        // 調査用に、SYNCを作って詰めて文字にするまでの時間と、送る時の大きさを測る
        double started = Time.realtimeSinceStartupAsDouble;
        var wire = SyncCodec.Encode(Snapshot(), playerOrder);
        string json = JsonUtility.ToJson(wire);
        RecordStat(ref statBuild, (float)(Time.realtimeSinceStartupAsDouble - started) * 1000f);
        RecordStat(ref statBytes, SyncCodec.EstimatePackedBytes(wire, WireProtocolVersion));
        if (NetworkManager.Instance != null) NetworkManager.Instance.SendData("MP_SYNC", json);
        lastSyncLocal = RealNow;
        // ホスト自身も、ゲストと同じ「詰めて戻した」値で表示する(丸めの差までそろえる)
        var sync = SyncCodec.Decode(wire, playerOrder);
        if (sync == null) { Debug.LogWarning("SYNCを詰め直せませんでした"); return; }
        lastSyncContents = sync;
        playback.Enqueue(sync, RealNow);
    }

    // ▼【新規追加】SYNCに入れるプレイヤーの並び順(試合の設定の順)。両側で同じ設定を持っているのでIDは送らない
    private List<string> playerOrder = new List<string>();
    // React(HostRoom.js)の PROTOCOL_VERSION と同じ値。送る時の大きさの見積もり(ログ)にだけ使う
    const int WireProtocolVersion = 9;
    // ▼【新規追加】調査用：ONにすると、最後に送った(ゲストは受け取った)SYNCの中身を、項目名つきでログに出す(5秒ごと)
    [Tooltip("ONにすると、SYNCの中身を項目名つきの読める形で5秒ごとにコンソールへ出す(調査用)")]
    public bool logSyncContents = false;
    private MultiplayerSync lastSyncContents;

    void ResetPlayback()
    {
        playback.Clear();
        playback.Delay = Mathf.Max(0f, maxDisplayDelaySeconds);
        playerOrder = config != null && config.players != null ? config.players.Select(p => p.playerId).ToList() : new List<string>();
        lastSyncContents = null;
        playback.MaxSendGap = MaxSendGap;
        guestDelays.Clear(); delayLowerSince = -1f; nextDelayReport = 0f;
        dueSnapshots.Clear(); truePoses.Clear(); displayPosesApplied = false; displayCenters.Clear();
        finishPresentationPending = false; playbackStopped = false; nextStatsLog = 0f;
        displayPhase = "IDLE"; receivedCountdownRemaining = 0f; lastSyncLocal = -100f; syncClock = -1f; lastPhysicsStep = -100f;
        playback.LatencyCompensation = 0f;
    }

    // ▼【新規追加】React側ではカウントダウンを表示しないため、SceneController.countdownText
    // （ローカルデモと共用のTMP）をマルチプレイ中もそのまま使って「3・2・1・GO!」を表示する。
    // Host/Client問わず、毎フレームCountdownRemainingを反映するだけ
    void UpdateCountdownUi()
    {
        if (countdownText == null) return;
        // ▼【変更】ホストの phase は表示より先に進むので、再生中のSYNCの段階(displayPhase)で出す
        if (displayPhase == "COUNTDOWN")
        {
            if (countdownUiPhase != "COUNTDOWN") countdownText.gameObject.SetActive(true);
            countdownText.text = Mathf.CeilToInt(CountdownRemaining).ToString();
        }
        else if (countdownUiPhase == "COUNTDOWN")
        {
            // ちょうどCOUNTDOWNを抜けた瞬間：GO!を一瞬見せてから消す
            countdownText.text = "GO!";
            countdownGoHideAt = Time.unscaledTime + 1f;
        }
        else if (countdownText.gameObject.activeSelf && Time.unscaledTime >= countdownGoHideAt)
        {
            countdownText.gameObject.SetActive(false);
        }
        countdownUiPhase = displayPhase;
    }

    void FixedUpdate()
    {
        // ▼【修正】カウントダウン中も(PLAYING同様に)物理演算だけは進める。ダメージ判定・勝敗判定は
        // 引き続きIsPlayingになってからのみ行う（QueueHit側もIsPlayingガード済みなので二重に安全）
        if (!IsHost || !IsSimulating) return;
        UpdateTargets(false);
        // 制圧の残り時間は実時間で切れるので、毎ステップ配り直して独楽の追尾抑止を最新にする
        RefreshSuppression();
        // 引き寄せの力と薙ぎ払いは、物理を進める前に積む（QueueHitはこのステップの裁定に乗る）
        UpdateJudgment();
        HoldBossInPlace();
        // ▼【修正】オレ達シールド展開中も本体は無敵にする(SwordBattle.TakeDamage側の無敵判定と同じ条件)。
        // これが無いと、Client側は正しいHPを受け取れても、Host自身のOnCollisionEnter2D→QueueHitでは
        // シールドの反射に加えて本体にも通常ダメージが通ってしまっていた。
        // ▼【新規追加】残機モードのリスポーン直後無敵(IsRespawnInvincible)もここに加える。
        // これが無いと見た目は点滅していても、Host権威のダメージ判定では素通しになってしまう
        // ▼【変更】オレ達シールドは無敵ではなく、受けるダメージを減らす（QueueHit）
        // ▼【変更】独楽モードの突進は無敵ではなく、受けるダメージが減る（ShieldedDamage）
        foreach (var p in swords)
        {
            invulnerable[p.Key] = p.Value.DashInvulnerable || p.Value.IsRespawnInvincible;
            dashingAtStep[p.Key] = p.Value.isDashing;
        }
        UpdateKillerFreezes();
        Physics2D.Simulate(Time.fixedDeltaTime);
        AdvanceSyncClock();
        if (!IsPlaying) { MaybeEmitSync(); return; }
        DetectFallOuts();
        rules.ResolveStep(++physicsTick, hits, forfeits, fallOuts);
        hits.Clear(); forfeits.Clear(); fallOuts.Clear();
        RecordHitEvents();
        foreach (var score in rules.Players)
        {
            // ▼【新規追加】残機モード：このtickで次の剣に持ち替わったプレイヤーを検知し、見た目を復活させる。
            // 直後のApplyMultiplayerHealth(score.Hp, ...)が新しい剣のmaxHpを基準にHPを反映する。
            // 剣が壊れたtickはHP0が届くだけなので、ApplyMultiplayerHealthが撃破と同じやられ演出を始め、
            // 待ち時間が明けて CurrentLifeIndex が進んだtickにここで次の剣を出す
            if (livesModeActive && lifeIndexByPlayer.TryGetValue(score.PlayerId, out var knownLifeIndex) && knownLifeIndex != score.CurrentLifeIndex)
            {
                lifeIndexByPlayer[score.PlayerId] = score.CurrentLifeIndex;
                ReviveForNextLife(score.PlayerId, score.CurrentLifeIndex);
            }
            bool wasCrit = criticalHitThisTick.Remove(score.PlayerId);
            if (wasCrit) critSeq[score.PlayerId] = critSeq.TryGetValue(score.PlayerId, out var seq) ? seq + 1 : 1;
            swords[score.PlayerId].ApplyMultiplayerHealth(score.Hp, wasCrit);
        }
        criticalHitThisTick.Clear();
        if (rules.Ended)
        {
            // ▼ ちょうど今決着したプレイヤーのApplyMultiplayerHealthで加えた吹っ飛ばしの力を、
            // 完全停止する前に一度だけ反映させる(ローカルのDefeatRoutineも力を加えた直後にまだ動ける)
            Physics2D.Simulate(Time.fixedDeltaTime);
            // Deliver final HP/death state before the separately acknowledged result.
            EmitSync();
            var result = new MultiplayerResult { matchId = config.matchId, winnerId = rules.WinnerId, draw = rules.Draw,
                winnerTeam = rules.WinnerTeam,
                standings = rules.Players.Select(p => new MultiplayerScore { playerId = p.PlayerId, rank = p.Rank,
                    damageDealt = p.DamageDealt, damageTaken = p.DamageTaken, kills = p.Kills,
                    eliminationTick = p.EliminationTick, eliminationReason = p.EliminationReason }).ToArray() };
            Emit("RESULT", result);
            FinishMultiplayer(JsonUtility.ToJson(result));
            return;
        }
        // HPの反映まで済んでから送る(このステップのダメージの記録も同じSYNCに乗る)
        MaybeEmitSync();
    }

    // byBody：剣の本体で当てたか。分身・リーフシールドからの攻撃は false で呼ぶ
    // lifestealRate：実際に減らしたHPのうち、攻撃した側が回復する割合（0〜1）。回復はMatchRulesがダメージ確定後に行う
    public void QueueHit(SwordBattle attacker, SwordBattle target, int damage, Vector2 hitPoint, bool isCrit = false, bool byBody = true,
        float lifestealRate = 0f)
    {
        // 残機制で次の剣を待っている人は、試合に残っていても場に剣が無いので、攻撃も被弾もしない
        if (!IsHost || !IsPlaying || target.MultiplayerOwner != this || attacker.MultiplayerOwner != this ||
            !rules.Get(target.PlayerId).OnField || !rules.Get(attacker.PlayerId).OnField) return;
        // 味方同士はダメージにしない。弾き合いはOnCollisionEnter2D側で既に済んでいるので、
        // ここで捨てるのは数値・撃破数・ダメージ表示だけ。最終的な裁定はMatchRules側でも同じ条件で行う。
        if (rules.Get(attacker.PlayerId).Team == rules.Get(target.PlayerId).Team) return;
        // オレ掌握斬を受けている剣は攻撃力ゼロ。入力を止めるだけでは、慣性で突っ込んだ衝突や
        // 発動済みの分身・シールドからダメージが通ってしまうので、与える側の経路をここで断つ。
        // 与えるダメージが消えるだけで、受ける側としては通常どおり成立する。
        if (IsSuppressed(attacker.PlayerId)) return;
        // オレ達シールドが出ている相手は、受けるダメージが減る
        damage = target.ShieldedDamage(damage);
        // Two dashes clashing in koma mode break each other's guard.
        bool blocked = invulnerable.ContainsKey(target.PlayerId) && invulnerable[target.PlayerId];
        // 突進は無敵ではなくなったので、無敵かどうかではなく突進しているかで見る
        bool clash = SwordController.isKomaMode && dashingAtStep.TryGetValue(attacker.PlayerId, out var attackerDashing) && attackerDashing;
        if (!blocked || clash)
        {
            // MatchRules は範囲外の回復率を拒否するので、物理ステップの途中で例外にならないよう0〜1に収めて渡す
            float rate = float.IsNaN(lifestealRate) ? 0f : Mathf.Clamp01(lifestealRate);
            hits.Add(new Hit(attacker.PlayerId, target.PlayerId, damage, rate));
            // ▼【新規追加】クリティカル/弱点情報はMatchRulesのHitには乗らない(複数攻撃者の同時ヒットで
            // 合算されるため)ので、ここで別途覚えておいてこのtickのApplyMultiplayerHealthに渡す
            if (isCrit) criticalHitThisTick[target.PlayerId] = true;
            var key = (attacker.PlayerId, target.PlayerId);
            bool hadDetail = hitDetailsThisStep.TryGetValue(key, out var detail);
            // 位置は一番大きいヒットのもの（MatchRulesが採用する方）。クリティカルと本体の当たりは1つでもあれば立てる
            if (!hadDetail || damage > detail.damage)
                hitDetailsThisStep[key] = (damage, hitPoint, isCrit || (hadDetail && detail.crit), byBody || (hadDetail && detail.body));
            else
                hitDetailsThisStep[key] = (detail.damage, detail.point, detail.crit || isCrit, detail.body || byBody);
        }
    }

    // ▼【新規追加】このステップで実際に通ったダメージを、ダメージ数字の記録にする（Host専用）。
    // Host自身の画面にはここで表示し、ゲストには次のSYNCで同じ記録を送る
    void RecordHitEvents()
    {
        foreach (var record in rules.LastStepDamage)
        {
            hitDetailsThisStep.TryGetValue((record.AttackerId, record.TargetId), out var detail);
            var evt = new MultiplayerHitEvent { seq = ++hitEventSeq, attackerId = record.AttackerId,
                // 撃破の一撃は、残りHPで頭打ちする前の威力を見せる（残りHP3の相手を120で倒したら「120」）
                targetId = record.TargetId, damage = record.Lethal ? record.RawDamage : record.Amount,
                // 決着の一撃は、脱落させた一撃だけ。相打ちで次の剣が残っている側（勝った側）の剣が壊れても決着の印にはしない
                crit = detail.crit, lethal = record.Lethal, final = record.Lethal && rules.Ended && !rules.Get(record.TargetId).Alive,
                x = detail.point.x, y = detail.point.y };
            // 位置が取れなかった時（通常は起きない）は、対象の剣の中心に出す
            if (detail.damage == 0 && swords.TryGetValue(record.TargetId, out var fallback))
            {
                evt.x = fallback.currentCenterPosition.x; evt.y = fallback.currentCenterPosition.y;
            }
            recentHitEvents.Add((RealNow, evt));
            // ▼【変更】数字と火花はホストでもここでは出さず、SYNCの再生(ApplySnapshotState)が表示用の位置に合わせて遅らせて出す
            // 本体で剣を壊した側を短く止める。決着の一撃は試合全体のスロー（MatchEndCinematic）に任せ、
            // 同じ一撃で自分も倒れた（相打ち）時は止めない
            if (record.Lethal && !rules.Ended && detail.body && rules.Get(record.AttackerId).OnField) FreezeKiller(record.AttackerId);
            // オレ達シールド：本体が実際にダメージを受けたら、分身の耐久を減らし、本体で殴ってきた相手に返す（下でまとめて）
            if (record.Amount > 0 && swords.TryGetValue(record.TargetId, out var shielded) && shielded != null &&
                shielded.IsAlive && shielded.HasActiveLeafShield)
            {
                swords.TryGetValue(record.AttackerId, out var attackerSword);
                shieldedBodyHits.Add((shielded, attackerSword, detail.point, detail.body));
            }
        }
        hitDetailsThisStep.Clear();
        // 返しのダメージはこの時点で次の物理ステップ分として積む（このステップの記録を消した後に積むので、消されない）
        foreach (var hit in shieldedBodyHits) hit.target.OnShieldedBodyHit(hit.attacker, hit.point, hit.byBody);
        shieldedBodyHits.Clear();
    }

    private readonly List<(SwordBattle target, SwordBattle attacker, Vector2 point, bool byBody)> shieldedBodyHits =
        new List<(SwordBattle target, SwordBattle attacker, Vector2 point, bool byBody)>();

    // ▼【新規追加】分身の色を変える（オレ達シールドの分身が削れて半透明になった時など）。次のSYNCからゲストにも届く
    public void SetCloneColor(string id, Color color)
    {
        if (id != null && activeClones.TryGetValue(id, out var entry)) activeClones[id] = (entry.obj, entry.ownerId, color, entry.spriteIndex);
    }

    // ▼【新規追加】表示中のステージの当たり判定（Rigidbodyを持たない床・壁）の一番下を測る。
    // ステージごとに床の高さが大きく違うので、決め打ちの値にはしない。測れなければ場外の判定はしない
    void MeasureStageBottom(params GameObject[] stages)
    {
        hasStageBottom = false;
        Physics2D.SyncTransforms();
        foreach (var stage in stages)
        {
            if (stage == null || !stage.activeInHierarchy) continue;
            foreach (var col in stage.GetComponentsInChildren<Collider2D>())
            {
                if (!col.enabled || col.isTrigger) continue;
                if (col.attachedRigidbody != null && col.attachedRigidbody.bodyType != RigidbodyType2D.Static) continue;
                float bottom = col.bounds.min.y;
                if (!hasStageBottom || bottom < stageBottomY) stageBottomY = bottom;
                hasStageBottom = true;
            }
        }
        if (!hasStageBottom) Debug.LogWarning("場外の線を引けません：表示中のステージに床の当たり判定が見つかりませんでした");
    }

    // 剣の一番上の高さ。当たり判定があればその上端、無ければ見た目の上端を使う
    static float SwordTop(SwordBattle sword)
    {
        bool found = false;
        float top = 0f;
        foreach (var col in sword.GetComponentsInChildren<Collider2D>())
        {
            if (!col.enabled) continue;
            top = found ? Mathf.Max(top, col.bounds.max.y) : col.bounds.max.y;
            found = true;
        }
        if (found) return top;
        foreach (var r in sword.GetComponentsInChildren<SpriteRenderer>())
        {
            if (!r.enabled) continue;
            top = found ? Mathf.Max(top, r.bounds.max.y) : r.bounds.max.y;
            found = true;
        }
        return found ? top : sword.transform.position.y;
    }

    // 剣がまるごとステージの一番下より下にあるか（margin を足すとさらにその分だけ下）。
    // 床の一番下より下は、ステージの中で普通に動いている剣が来られる場所ではない
    public bool IsBelowStage(SwordBattle sword, float margin = 0f)
    {
        return hasStageBottom && sword != null && SwordTop(sword) < stageBottomY - margin;
    }

    // 物理を進めた後に呼ぶ（Host専用）。場外の線より下に続けていた剣を、このステップの場外として MatchRules に渡す
    void DetectFallOuts()
    {
        if (!hasStageBottom) return;
        foreach (var pair in swords)
        {
            var sword = pair.Value;
            bool below = sword != null && sword.IsAlive && rules.Get(pair.Key).OnField && IsBelowStage(sword, FallOutMargin);
            if (!below) { belowStageSteps.Remove(pair.Key); continue; }
            int steps = (belowStageSteps.TryGetValue(pair.Key, out var counted) ? counted : 0) + 1;
            if (steps < FallOutConfirmSteps) { belowStageSteps[pair.Key] = steps; continue; }
            belowStageSteps.Remove(pair.Key);
            fallOuts.Add(pair.Key);
            Debug.Log($"場外：{pair.Key} がステージの下へ落ちたので退場させます (y={sword.transform.position.y:F1}, 線={stageBottomY - FallOutMargin:F1})");
        }
    }

    void FreezeKiller(string playerId)
    {
        if (!bodies.TryGetValue(playerId, out var rb) || rb == null) return;
        int untilTick = physicsTick + Mathf.CeilToInt(KillerFreezeSeconds / Time.fixedDeltaTime);
        // 止まっている間にもう一本壊した時は、止める時間だけ延ばす（戻す速度は最初に止めた時のまま）
        if (killerFreezes.TryGetValue(playerId, out var current))
        {
            killerFreezes[playerId] = (untilTick, current.velocity, current.angularVelocity, current.constraints);
            return;
        }
        killerFreezes[playerId] = (untilTick, rb.linearVelocity, rb.angularVelocity, rb.constraints);
        rb.linearVelocity = Vector2.zero; rb.angularVelocity = 0f;
        rb.constraints = RigidbodyConstraints2D.FreezeAll;
    }

    // ▼【新規追加】1vs3：3人側の隣どうしの剣の間に、開始の時点で最低これだけ空ける
    public const float TrioSpawnGap = 1f;

    // ▼【新規追加】1vs3：3人側の剣を、開始の時点で隣どうしが触れないように並べ直す。
    // シーンの立ち位置（SceneController.sword1v3Positions）は3人の間隔が3で、剣の横幅（柄によって約3〜3.3）とほぼ同じため、
    // 隣の柄と触れた（柄によっては重なった）まま物理が動き出し、最初の一瞬に鍔迫り合いの弾きで飛ばされていた。
    // 並び順と3人のまん中の位置はそのままにして、間だけを広げる。間が足りていれば動かさない。
    // ホストとゲストは同じ設定と剣から同じように並べるので、どちらの画面でも同じ位置から始まる
    void SpreadTrioApart()
    {
        if (!soloModeActive) return;
        var trio = config.players.Where(p => !IsBoss(p) && swords.TryGetValue(p.playerId, out var s) && s != null)
            .Select(p => (id: p.playerId, sword: swords[p.playerId]))
            .OrderBy(t => t.sword.transform.position.x).ToList();
        if (trio.Count < 2) return;
        var from = trio.Select(t => t.sword.transform.position.x).ToList();
        var reach = trio.Select(t => HorizontalReach(t.sword)).ToList();
        var to = new List<float> { from[0] };
        for (int i = 1; i < trio.Count; i++)
            to.Add(Mathf.Max(from[i], to[i - 1] + reach[i - 1].right + TrioSpawnGap + reach[i].left));
        float shift = (from[0] + from[from.Count - 1] - to[0] - to[to.Count - 1]) / 2f;
        for (int i = 0; i < trio.Count; i++)
        {
            float x = to[i] + shift;
            if (Mathf.Approximately(x, from[i])) continue;
            var t = trio[i].sword.transform;
            t.position = new Vector3(x, t.position.y, t.position.z);
            if (bodies.TryGetValue(trio[i].id, out var rb) && rb != null) rb.position = t.position;
            if (spawnPositionByPlayer != null && spawnPositionByPlayer.TryGetValue(trio[i].id, out var spawn))
                spawnPositionByPlayer[trio[i].id] = new Vector3(x, spawn.y, spawn.z);
        }
        Physics2D.SyncTransforms();
    }

    // 剣の当たり判定（刀身と柄）が、剣の位置から左右へどこまで広がっているか
    static (float left, float right) HorizontalReach(SwordBattle sword)
    {
        float x = sword.transform.position.x, left = 0f, right = 0f;
        foreach (var col in sword.GetComponentsInChildren<Collider2D>())
        {
            if (!col.enabled || col.isTrigger) continue;
            left = Mathf.Max(left, x - col.bounds.min.x);
            right = Mathf.Max(right, col.bounds.max.x - x);
        }
        return (left, right);
    }

    // 同じ陣営の、場に出ている剣。陣営があるのは1vs3だけなので、個人戦では常に空。
    // 大回転斬（SwordBattle.IgnoreTeammateCollisions）とオレ達アタックの分身（SwordBattle.FireCloneFromMaster）が、
    // 味方をすり抜けるために使う
    public IEnumerable<SwordBattle> TeammateSwordsOf(string playerId)
    {
        if (!soloModeActive || config == null || playerId == null) yield break;
        foreach (var mate in config.players)
        {
            if (!AreTeammates(playerId, mate.playerId)) continue;
            if (swords.TryGetValue(mate.playerId, out var sword) && sword != null && sword.IsAlive) yield return sword;
        }
    }

    // 敵の剣（自分と味方以外で、生きているもの）。オレ達シールドの輪が、一番近い敵を探すのに使う
    public IEnumerable<SwordBattle> OpponentSwordsOf(string playerId)
    {
        foreach (var pair in swords)
        {
            if (pair.Key == playerId || pair.Value == null || !pair.Value.IsAlive || AreTeammates(playerId, pair.Key)) continue;
            yield return pair.Value;
        }
    }

    // 別の2人が同じ陣営か。陣営があるのは1vs3だけなので、個人戦では常に false
    public bool AreTeammates(string a, string b)
    {
        if (!soloModeActive || config == null || a == null || b == null || a == b) return false;
        var pa = config.players.FirstOrDefault(p => p.playerId == a);
        var pb = config.players.FirstOrDefault(p => p.playerId == b);
        return pa != null && pb != null && pa.team == pb.team;
    }

    // 撃破で短く止められている最中か。止まっている間は必殺技の時間も進めない（SwordBattle.WaitSkillTime）。
    // 止めているのはホストだけなので、ゲストでは常に false
    public bool IsKillerFrozen(string playerId)
    {
        return playerId != null && killerFreezes.ContainsKey(playerId);
    }

    // 物理を進める前に毎ステップ呼ぶ。時間が来た剣と、止まっている間に倒された剣の止めを解く
    void UpdateKillerFreezes()
    {
        if (killerFreezes.Count == 0) return;
        foreach (var id in killerFreezes.Keys.ToList())
        {
            var freeze = killerFreezes[id];
            bool defeated = !swords.TryGetValue(id, out var sword) || sword == null || !sword.IsAlive;
            if (!defeated && physicsTick < freeze.untilTick) continue;
            killerFreezes.Remove(id);
            if (!bodies.TryGetValue(id, out var rb) || rb == null) continue;
            rb.constraints = freeze.constraints;
            if (defeated) continue;
            rb.linearVelocity = freeze.velocity; rb.angularVelocity = freeze.angularVelocity;
        }
    }

    // ▼【新規追加】ダメージ1件ぶんの数字と火花を出す。自分から見た関係（与えた／受けた／他人同士）で見た目を変える
    void ShowHitEvent(MultiplayerHitEvent evt)
    {
        if (evt == null || evt.damage <= 0 || evt.targetId == null || !swords.TryGetValue(evt.targetId, out var target)) return;
        swords.TryGetValue(evt.attackerId ?? "", out var attacker);
        string local = config.localPlayerId;
        var relation = evt.attackerId == local ? DamagePopup.Relation.Dealt
            : evt.targetId == local ? DamagePopup.Relation.Taken : DamagePopup.Relation.Others;
        Color attackerColor = attacker != null ? attacker.PlayerMainColor : Color.white;
        var popup = target.PlayHitVisual(new Vector2(evt.x, evt.y), evt.damage, evt.crit, evt.lethal, evt.final, relation, attackerColor);
        if (evt.final)
        {
            if (!finalKoTargets.Contains(evt.targetId)) finalKoTargets.Add(evt.targetId);
            if (popup != null) finalKoNumbers.Add(popup.transform);
        }
    }

    // ▼【新規追加】決着後にカメラが寄る先と大きさ。倒された剣が1人ならその剣を FinishZoom 倍で追う。
    // 2人以上なら撃破の数字の真ん中へ、数字が全部収まる大きさで寄る（寄りすぎず、決着の瞬間より引かない）
    bool TryGetFinishFocus(Camera camera, out Vector3 focus, out float size)
    {
        focus = Vector3.zero; size = finishCameraSize;
        if (finishCameraSize <= 0f) return false;
        if (finalKoTargets.Count == 1 && swords.TryGetValue(finalKoTargets[0], out var fallen) && fallen != null)
        {
            var bounds = new Bounds(fallen.transform.position, Vector3.zero);
            foreach (var r in fallen.GetComponentsInChildren<SpriteRenderer>()) bounds.Encapsulate(r.bounds);
            focus = bounds.center; size = finishCameraSize / FinishZoom;
            return true;
        }
        var numbers = finalKoNumbers.Where(n => n != null).Select(n => n.position).ToList();
        if (numbers.Count == 0) return false;
        float minX = numbers.Min(p => p.x), maxX = numbers.Max(p => p.x), minY = numbers.Min(p => p.y), maxY = numbers.Max(p => p.y);
        focus = new Vector3((minX + maxX) / 2f, (minY + maxY) / 2f, 0f);
        float margin = finishCameraSize / 10f;
        float need = Mathf.Max((maxY - minY) / 2f + 3f * margin, ((maxX - minX) / 2f + 5f * margin) / camera.aspect);
        size = Mathf.Clamp(need, finishCameraSize / FinishZoom, finishCameraSize);
        return true;
    }

    // ▼【新規追加】撃破されて消え切るまでの剣・抜け殻を、カメラの画角に含める／外す
    public void AddCameraTarget(Transform target) { if (target != null && !extraCameraTargets.Contains(target)) extraCameraTargets.Add(target); }
    public void RemoveCameraTarget(Transform target) { extraCameraTargets.Remove(target); }

    // ▼【新規追加】ローカルのBattleCamera.TriggerShakeと同じ役割。BattleCameraはマルチプレイ中は
    // 無効化されているため、代わりにこのマネージャーが自分のLateUpdate()でシェイクを消費する
    // decays：最初が一番強く、時間とともに弱まって収まる揺れにする。
    // relativeToView：magnitude を「カメラの縦の大きさに対する割合」として扱う（寄っても引いても画面上で同じ揺れ幅になる）
    public void TriggerShake(float duration, float magnitude, bool decays = false, bool relativeToView = false)
    {
        shakeDuration = duration; shakeMagnitude = magnitude; shakeTotal = duration; shakeDecays = decays; shakeRelative = relativeToView;
    }

    // ▼【新規追加】柄迫り合い・壁バウンドなどダメージを伴わない衝突演出は、Host側のOnCollisionEnter2Dでしか
    // 起きないためゲスト側の画面には何も表示されない。SYNCで単調増加カウンタとして配信し、
    // ゲスト側は値が増えたことを検知して同じ演出(PlayClashEffect)を一度だけ再生する
    public void NotifyClash(string playerId)
    {
        if (playerId == null) return;
        clashSeq[playerId] = clashSeq.TryGetValue(playerId, out var seq) ? seq + 1 : 1;
    }

    // ▼【新規追加】分身突進・リーフシールドなどの付随体1体をSYNC配信対象として登録し、識別用IDを返す。
    // spriteIndexは「持ち主の手持ちの剣の何番目の形をしているか」(0=現在装備中)。残機モードのON/OFFに
    // 関わらず使う。特定の剣に紐付かない場合は-1のままでよい
    public string RegisterClone(GameObject clone, string ownerId, Color color, int spriteIndex = -1)
    {
        string id = "clone" + (++cloneIdSeq);
        activeClones[id] = (clone, ownerId, color, spriteIndex);
        return id;
    }

    // ▼【新規追加】あるプレイヤーが「今まさに使っている」剣が手持ちの何番目かを返す
    // (lifeIndexByPlayerはHost/Client双方でReviveForNextLife検知のために常に最新へ更新されており、
    // 残機モードでなければ常に0のまま＝装備中の剣)。分身系必殺技が「現在の自分＋まだ使っていない
    // 残りの剣」を並べる基準として、残機モードのON/OFFに関わらず使う
    public int GetCurrentLifeIndex(string playerId)
    {
        return lifeIndexByPlayer.TryGetValue(playerId, out var idx) ? idx : 0;
    }

    // ▼【新規追加】あるプレイヤーの手持ちの剣のうちlifeIndex番目の見た目をSpriteとして返す(base64から
    // 遅延生成してキャッシュ)。分身系必殺技が、装備中でない手持ちの剣の形を借りるために使う。
    // 残機モードのON/OFFに関わらず動作し、手持ちが1本・2本しかなくても(lives.Count>=1が保証されているため)
    // 範囲外エラーにはならない
    public Sprite GetLifeSprite(string playerId, int lifeIndex)
    {
        if (ownedSwordsByPlayer == null || !ownedSwordsByPlayer.TryGetValue(playerId, out var lives) || lives.Count == 0) return null;
        int idx = ((lifeIndex % lives.Count) + lives.Count) % lives.Count;
        if (!lifeSpriteCache.TryGetValue(playerId, out var cache) || cache.Length != lives.Count)
        {
            cache = new Sprite[lives.Count];
            lifeSpriteCache[playerId] = cache;
        }
        if (cache[idx] == null) cache[idx] = SwordGenerator.CreateSpriteFromBase64(lives[idx].imageStr);
        return cache[idx];
    }

    // ▼【新規追加】分身が消えた（命中・壁ヒット・寿命切れ）ときに登録を解除する。これでSYNCから外れ、
    // クライアント側のSyncClones()もこのIDを見なくなって見た目の分身も消える
    public void UnregisterClone(string id)
    {
        if (id != null) activeClones.Remove(id);
    }

    // ▼【新規追加】オレ達アタックの分身が消えた時：消え方も次のSYNCでゲストへ送る（同じ消え方の演出を出すため）
    // ▼【変更】ダメージの記録と同じく、消えてから EventResendSeconds 秒の間は毎回載せる(ゲストは、もう消した分身の知らせは無視する)
    readonly List<(float at, MultiplayerCloneEnd end)> recentCloneEnds = new List<(float, MultiplayerCloneEnd)>();

    public void UnregisterClone(string id, CloneRushEnd kind, Vector2 position, float angle)
    {
        UnregisterClone(id, (int)kind, position, angle);
    }

    // kind はオレ達アタックなら CloneRushEnd、オレ達シールドなら LeafShieldEnd の値
    public void UnregisterClone(string id, int kind, Vector2 position, float angle)
    {
        if (id == null || !activeClones.ContainsKey(id)) return;
        activeClones.Remove(id);
        recentCloneEnds.Add((RealNow, new MultiplayerCloneEnd { id = id, kind = kind, x = position.x, y = position.y, angle = angle }));
    }

    // ▼【新規追加】ゲストの画面に、このプレイヤーのオレ達シールドの分身が出ているか（守っている間のふちどりに使う）
    public bool HasShieldVisuals(string ownerId)
    {
        foreach (var pair in cloneSyncTargets)
            if (pair.Value != null && pair.Value.ownerId == ownerId && pair.Value.phase == 0 &&
                cloneVisuals.TryGetValue(pair.Key, out var visual) && visual != null) return true;
        return false;
    }

    // ▼【変更】自分の操作は、画面に「GO!」が出てから受け付ける(ホストは試合の開始が表示より先に来るので、表示に合わせる)
    public void SubmitLocalInput(bool right)
    {
        if (!IsPlaying || displayPhase != "PLAYING" || !swords[config.localPlayerId].IsAlive) return;
        Emit("INPUT", new MultiplayerCommand { matchId = config.matchId, action = "PRIMARY", direction = right ? "RIGHT" : "LEFT" });
    }
    // ▼【新規追加】必殺技専用ボタン/スペースキー用の送信。方向は不要
    public void SubmitLocalUltimate()
    {
        if (!IsPlaying || displayPhase != "PLAYING" || !swords[config.localPlayerId].IsAlive) return;
        Emit("INPUT", new MultiplayerCommand { matchId = config.matchId, action = "ULTIMATE" });
    }
    // ▼【新規追加】1vs3：ボスの制圧。撃てるかどうかの判定はHost側で行うので、ここでは送るだけ
    public void SubmitLocalSuppress()
    {
        if (!IsPlaying || displayPhase != "PLAYING" || !soloModeActive || !swords[config.localPlayerId].IsAlive) return;
        Emit("INPUT", new MultiplayerCommand { matchId = config.matchId, action = "SUPPRESS" });
    }
    [UnityEngine.Scripting.Preserve]
    public void ReceiveMultiplayerInput(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerCommand>(json);
        if (!Matches(msg) || !IsHost || !IsPlaying || msg.playerId == null || !swords.ContainsKey(msg.playerId) ||
            msg.seq <= sequences[msg.playerId] || Time.unscaledTime - inputTimes[msg.playerId] < .04f) return;
        if (msg.action == "PRIMARY" && (msg.direction == "LEFT" || msg.direction == "RIGHT"))
        {
            sequences[msg.playerId] = msg.seq; inputTimes[msg.playerId] = Time.unscaledTime;
            swords[msg.playerId].ExecuteMultiplayerAction(msg.direction == "RIGHT");
        }
        else if (msg.action == "SUPPRESS")
        {
            sequences[msg.playerId] = msg.seq; inputTimes[msg.playerId] = Time.unscaledTime;
            swords[msg.playerId].ExecuteMultiplayerSuppress();
        }
        else if (msg.action == "ULTIMATE")
        {
            sequences[msg.playerId] = msg.seq; inputTimes[msg.playerId] = Time.unscaledTime;
            swords[msg.playerId].ExecuteMultiplayerUltimate();
        }
    }
    // ▼【新規追加】ゲスト：React(RoomSession)が測ったホストとの往復時間(ms、直近の最小)を受け取る。
    // 片道ぶん(往復の半分)だけ再生を先へずらし、ホストの画面と同じ瞬間を映す(SyncPlayback.LatencyCompensation)
    [UnityEngine.Scripting.Preserve]
    public void SetNetworkRtt(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerRtt>(json);
        if (config == null || IsHost || msg == null || msg.matchId != config.matchId || msg.rtt < 0f) return;
        playback.LatencyCompensation = msg.rtt / 2000f;
    }
    [UnityEngine.Scripting.Preserve]
    public void ForfeitMultiplayer(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerCommand>(json);
        if (Matches(msg) && IsHost && IsPlaying && msg.playerId != null && swords.ContainsKey(msg.playerId)) forfeits.Add(msg.playerId);
    }

    void UpdateTargets(bool force)
    {
        var candidates = TargetCandidates();
        bool interval = Time.unscaledTime >= nextTargetUpdate;
        foreach (var p in swords)
        {
            string current = targets[p.Key];
            if (!force && !interval && current != null && swords[current].IsAlive) continue;
            targets[p.Key] = BattlePolicies.Target(p.Key, p.Value.transform.position.x, p.Value.transform.position.y, candidates, current, p.Value.isDashing);
            p.Value.GetComponent<SwordController>().enemyTarget = targets[p.Key] == null ? null : swords[targets[p.Key]].transform;
        }
        if (interval) nextTargetUpdate = Time.unscaledTime + .25f;
    }

    MultiplayerSync Snapshot()
    {
        float expired = RealNow - EventResendSeconds;
        recentHitEvents.RemoveAll(e => e.at < expired);
        recentCloneEnds.RemoveAll(e => e.at < expired);
        var hitEvents = recentHitEvents.Select(e => e.evt).ToArray();
        var cloneEnds = recentCloneEnds.Select(e => e.end).ToArray();
        return new MultiplayerSync { matchId = config.matchId, tick = ++syncTick, time = syncClock >= 0f ? syncClock : RealNow, delay = playback.Delay, phase = phase, hits = hitEvents, cloneEnds = cloneEnds,
            judgmentSeq = judgmentSeq, judgmentX = judgmentSyncCentre.x, judgmentY = judgmentSyncCentre.y,
            countdownRemaining = phase == "COUNTDOWN" ? Mathf.Max(0, countdownEnd - Time.unscaledTime) : 0,
            players = config.players.Select(p => {
                var sword = swords[p.playerId]; var pos = sword.transform.position;
                var center = SwordController.isKomaMode ? (Vector3)bodies[p.playerId].worldCenterOfMass : pos;
                sword.currentCenterPosition = center;
                return new MultiplayerPlayerState { playerId = p.playerId, x = pos.x, y = pos.y,
                    rotation = sword.transform.eulerAngles.z, centerX = center.x, centerY = center.y,
                    hp = sword.hp, sp = sword.currentSp, isDashing = sword.isDashing, dashType = sword.currentDashType, spinPhase = sword.spinDashPhase, giantPhase = sword.giantSpinPhase,
                    clonePhase = sword.cloneRushPhase, cloneShots = sword.cloneRushShotsLeft, komaSpin = sword.komaSpinCharge,
                    // ▼ 巨大化一回転(hiltType:"1")の拡大がクライアント側にも見えるよう、剣本体のスケールも同期する
                    scale = sword.transform.localScale.x,
                    targetPlayerId = targets[p.playerId],
                    clashSeq = clashSeq.TryGetValue(p.playerId, out var cseq) ? cseq : 0,
                    critSeq = critSeq.TryGetValue(p.playerId, out var crseq) ? crseq : 0,
                    lifeIndex = rules.Get(p.playerId).CurrentLifeIndex,
                    livesRemaining = rules.Get(p.playerId).LivesRemaining,
                    suppressedRemaining = SuppressRemaining(p.playerId) };
            }).ToArray(),
            // ▼【新規追加】分身突進・リーフシールドなどの付随体の位置をクライアントへ配信する
            clones = activeClones.Where(kv => kv.Value.obj != null).Select(kv => new MultiplayerCloneState {
                id = kv.Key, ownerId = kv.Value.ownerId,
                x = kv.Value.obj.transform.position.x, y = kv.Value.obj.transform.position.y,
                rotation = kv.Value.obj.transform.eulerAngles.z, color = kv.Value.color, spriteIndex = kv.Value.spriteIndex,
                phase = CloneRushPhaseOf(kv.Value.obj)
            }).ToArray() };
    }

    [UnityEngine.Scripting.Preserve]
    public void SyncMultiplayer(string json)
    {
        if (config == null || IsHost) return;
        double started = Time.realtimeSinceStartupAsDouble;
        var wire = JsonUtility.FromJson<MultiplayerSyncWire>(json);
        var sync = wire != null ? SyncCodec.Decode(wire, playerOrder) : null;
        RecordStat(ref statRead, (float)(Time.realtimeSinceStartupAsDouble - started) * 1000f);
        if (wire != null) RecordStat(ref statBytes, SyncCodec.EstimatePackedBytes(wire, WireProtocolVersion));
        if (sync != null) lastSyncContents = sync;
        if (config == null || IsHost || sync == null || sync.matchId != config.matchId || sync.tick <= receivedTick || phase == "RESULT") return;
        if (sync.players == null || sync.players.Length != config.players.Length ||
            sync.players.Any(p => p == null || p.playerId == null || !swords.ContainsKey(p.playerId)) ||
            sync.players.Select(p => p.playerId).Distinct().Count() != config.players.Length) return;
        receivedTick = sync.tick;
        // ホストが決めた全員共通の遅延を使う(古いホストは送ってこないので、その時は自分の設定のまま)
        if (sync.delay > 0f) playback.Delay = Mathf.Min(sync.delay, 1f);
        // ▼【変更】届いた瞬間には反映せず、再生の時計(SyncPlayback)にため込む。反映は PlaybackLateUpdate が時刻順に行う
        playback.Enqueue(sync, RealNow);
    }

    // ▼【変更】以前の SyncMultiplayer の本体。再生の時計がそのSYNCの時刻に達した時に、位置以外(HP・技の段階・演出の合図など)を反映する。
    // ホストは物理と判定を自分で進めているので、ここでは「当たった場所に出す演出」(ダメージの数字と火花・柄迫り合い・掌握の輪)だけを
    // 表示用の位置に合わせて遅らせて出す。ゲストは従来どおり全部をここで反映する
    void ApplySnapshotState(MultiplayerSync sync)
    {
        if (config == null || sync == null || sync.players == null) return;
        // 画面に出す段階とカウントダウン(ホストもゲストも、再生中のSYNCの値を出す)
        if (phase != "RESULT") displayPhase = sync.phase;
        receivedCountdownRemaining = sync.countdownRemaining;
        if (!IsHost)
        {
            // 決着(RESULT)後にため込んだ残りを再生し切る間は、phaseを巻き戻さない
            if (phase != "RESULT") { phase = sync.phase; SwordBattle.isRoundStarted = IsPlaying; }
        }
        foreach (var data in sync.players)
        {
            if (data == null || data.playerId == null || !swords.TryGetValue(data.playerId, out var sword) || sword == null) continue;
            // ▼【新規追加】クリティカル演出・柄迫り合い等の演出は増分(カウンタが増えたか)でしか検知できないため、
            // 上書きする前の直近の値と比較する。初回同期時は前回値が無い(比較対象なし)ので発火しない
            syncTargets.TryGetValue(data.playerId, out var previous);
            bool wasCrit = previous != null && data.critSeq > previous.critSeq;
            bool clashed = previous != null && data.clashSeq > previous.clashSeq;
            syncTargets[data.playerId] = data;
            if (IsHost)
            {
                // 柄迫り合い・壁バウンドの火花と音。ホストの衝突(OnCollisionEnter2D)では出さず、表示用の位置に合わせてここで出す
                if (clashed) sword.PlayClashEffect();
                continue;
            }
            // ▼【新規追加】残機モード：Hostから届いたlifeIndexがこれまで認識していた値より増えていれば、
            // Hostのfixedupdateと同じ手順(ReviveForNextLife)でこちらの見た目も持ち替えさせる。
            // 剣が壊れた時はまずhp=0が届いてやられ演出が始まり、待ち時間が明けた後のSYNCでlifeIndexが進む
            if (livesModeActive && lifeIndexByPlayer.TryGetValue(data.playerId, out var knownLifeIndex) && data.lifeIndex != knownLifeIndex)
            {
                lifeIndexByPlayer[data.playerId] = data.lifeIndex;
                ReviveForNextLife(data.playerId, data.lifeIndex);
            }
            sword.ApplyMultiplayerHealth(data.hp, wasCrit);
            if (clashed) sword.PlayClashEffect();
            sword.ApplyMultiplayerVisuals(data.sp, data.isDashing, data.dashType, data.scale, data.spinPhase, data.giantPhase, data.clonePhase, data.cloneShots, data.komaSpin);
            // 残り秒数を「解ける時刻」に直して持つ。こうするとHostと同じ IsSuppressed() が使える。
            if (data.suppressedRemaining > 0f) suppressUntil[data.playerId] = Time.unscaledTime + data.suppressedRemaining;
            else suppressUntil.Remove(data.playerId);
            targets[data.playerId] = data.targetPlayerId;
        }
        // ボスが掌握を撃った（回数が増えた）ら、撃った場所に輪を出す。範囲に誰もいなくても出す。
        // 初回の同期では比べる相手がないので、途中から見始めた時に古い輪を出さないよう回数だけ覚える。
        if (receivedJudgmentSeq >= 0 && sync.judgmentSeq > receivedJudgmentSeq)
            StartJudgmentVisual(new Vector3(sync.judgmentX, sync.judgmentY, 0));
        receivedJudgmentSeq = sync.judgmentSeq;
        // ホストの分身は本物(activeClones)がそのまま表示される。見た目だけの分身を作るのはゲストだけ
        if (!IsHost) SyncClones(sync.clones, sync.cloneEnds);
        // ▼【新規追加】Hostから届いたダメージの記録を、まだ出していない番号のものだけ表示する
        if (sync.hits != null)
            foreach (var evt in sync.hits.Where(h => h != null).OrderBy(h => h.seq))
            {
                if (evt.seq <= shownHitEventSeq) continue;
                shownHitEventSeq = evt.seq;
                ShowHitEvent(evt);
            }
    }

    // ▼【新規追加】DisplayPoseDriver から LateUpdate の先頭で呼ばれる。再生の時計(SyncPlayback)を進め、
    // 剣と分身を前後2つのSYNCの間で補間した「表示用の位置」に置いてから、時刻に達したSYNCの中身(HP・演出の合図)を反映する。
    // 位置を先に置くのは、ここで出す演出(柄迫り合いの火花など)が表示用の位置を見るため。
    // ホストは本当の位置(物理・判定用)を先に覚えておき、次の FixedUpdate / Update の先頭(RestoreTruePoses)で戻す
    public void PlaybackLateUpdate()
    {
        if (config == null || playbackStopped || playback.Count == 0) return;
        if (IsHost) CaptureTruePoses();
        dueSnapshots.Clear();
        playback.Advance(RealNow, Time.unscaledDeltaTime, dueSnapshots.Add, out var from, out var to, out float t);
        LogPlaybackStats();
        double started = Time.realtimeSinceStartupAsDouble;
        if (from != null) ApplyInterpolatedPoses(from, to, t);
        foreach (var sync in dueSnapshots) ApplySnapshotState(sync);
        if (dueSnapshots.Count > 0) RecordStat(ref statApply, (float)(Time.realtimeSinceStartupAsDouble - started) * 1000f);
        dueSnapshots.Clear();
        if (finishPresentationPending && playback.Drained) { finishPresentationPending = false; FinishPresentation(); }
    }

    // ▼【新規追加】調査用：5秒ごとに、同期の届き方と表示のつまずきをブラウザのコンソールへ出す。
    // 受信=届いたSYNCの数 / 最大間隔=届く間隔の最大(ms) / 揺れ=届くまでの時間の最大と最小の差(ms) /
    // 待ち=表示が届いた分に追いついて止まった回数と合計(ms) / 遅い描画=33msを超えた画面の更新の回数と最大(ms)
    [Tooltip("ONにすると、同期の届き方と表示のつまずきを5秒ごとにコンソールへ出す(カクつきの調査用)")]
    public bool logPlaybackStats = false;
    private float nextStatsLog, statsStartedAt;
    private int slowFrames, statFrames;
    private float maxFrameMs;

    // 平均と最大を数える入れ物(5秒ごとにログへ出して空にする)
    struct Stat { public int count; public float sum, max; }
    private Stat statBuild, statRead, statApply, statBytes;
    static void RecordStat(ref Stat stat, float value) { stat.count++; stat.sum += value; stat.max = Mathf.Max(stat.max, value); }
    static string FormatStat(Stat stat, string unit, string format) =>
        stat.count == 0 ? "-" : $"平均{(stat.sum / stat.count).ToString(format)}{unit}/最大{stat.max.ToString(format)}{unit}";

    void LogPlaybackStats()
    {
        if (!logPlaybackStats && !logSyncContents) return;
        float frameMs = Time.unscaledDeltaTime * 1000f;
        if (frameMs > 33f) slowFrames++;
        maxFrameMs = Mathf.Max(maxFrameMs, frameMs);
        statFrames++;
        if (Time.unscaledTime < nextStatsLog) return;
        if (nextStatsLog > 0f && logSyncContents && lastSyncContents != null)
            Debug.Log($"[SyncContents] {(IsHost ? "host(送った)" : "guest(受け取った)")}\n{JsonUtility.ToJson(lastSyncContents, true)}");
        if (nextStatsLog > 0f && logPlaybackStats)
        {
            float fps = statFrames / Mathf.Max(0.001f, Time.unscaledTime - statsStartedAt);
            Debug.Log($"[SyncStats] {(IsHost ? "host" : "guest")} fps={fps:F0} 受信={playback.StatReceived} 最大間隔={playback.StatMaxGap * 1000f:F0}ms " +
                $"揺れ={playback.StatMaxJitter * 1000f:F0}ms 待ち={playback.StatStalls}回/{playback.StatStallSeconds * 1000f:F0}ms " +
                $"遅い描画={slowFrames}回(最大{maxFrameMs:F0}ms) 共通の遅延={playback.Delay * 1000f:F0}ms" +
                (IsHost ? $" ゲストの必要値={string.Join(",", guestDelays.Select(g => $"{g.Key}:{g.Value.delay * 1000f:F0}ms"))}"
                    : $" 自分の必要値={playback.NeededDelay * 1000f:F0}ms") +
                $" 送信回数設定={Mathf.Clamp(syncPerSecond, 10, 50)}/秒 SYNCの大きさ(送る形・推定)={FormatStat(statBytes, "B", "F0")}" +
                (IsHost ? $" 作成={FormatStat(statBuild, "ms", "F2")}" : $" 読み取り={FormatStat(statRead, "ms", "F2")}") +
                $" 反映={FormatStat(statApply, "ms", "F2")}" +
                (IsHost ? "" : $" 往復={playback.LatencyCompensation * 2000f:F0}ms 片道補正={playback.AppliedCompensation * 1000f:F0}ms"));
        }
        playback.ResetStats(); slowFrames = 0; maxFrameMs = 0f; statFrames = 0;
        statBuild = default; statRead = default; statApply = default; statBytes = default;
        statsStartedAt = Time.unscaledTime;
        nextStatsLog = Time.unscaledTime + 5f;
    }

    static MultiplayerPlayerState FindPlayer(MultiplayerSync sync, string playerId)
    {
        if (sync?.players == null) return null;
        foreach (var p in sync.players) if (p != null && p.playerId == playerId) return p;
        return null;
    }

    static MultiplayerCloneState FindClone(MultiplayerSync sync, string id)
    {
        if (sync?.clones == null) return null;
        foreach (var c in sync.clones) if (c != null && c.id == id) return c;
        return null;
    }

    // 起点(from)と次(to)のSYNCの間を割合 t で補間した位置・回転に、剣と分身を置く。to が無ければ起点の位置で待つ
    void ApplyInterpolatedPoses(MultiplayerSync from, MultiplayerSync to, float t)
    {
        if (from.players != null)
            foreach (var a in from.players)
            {
                if (a == null || a.playerId == null || !swords.TryGetValue(a.playerId, out var sword) || sword == null) continue;
                var b = to != null ? FindPlayer(to, a.playerId) : null;
                // 持ち替えで出現位置へ飛ぶ時(lifeIndexが変わる)と、ありえない距離を動いた時は、間を補間せず次のSYNCが反映されるまで手前で待つ
                if (b != null && (b.lifeIndex != a.lifeIndex ||
                    (b.x - a.x) * (b.x - a.x) + (b.y - a.y) * (b.y - a.y) > TeleportDistance * TeleportDistance)) b = null;
                float k = b != null ? t : 0f;
                var tr = sword.transform;
                Vector3 pos = b != null ? new Vector3(Mathf.Lerp(a.x, b.x, k), Mathf.Lerp(a.y, b.y, k), tr.position.z) : new Vector3(a.x, a.y, tr.position.z);
                float rot = b != null ? Mathf.LerpAngle(a.rotation, b.rotation, k) : a.rotation;
                Vector3 center = b != null ? new Vector3(Mathf.Lerp(a.centerX, b.centerX, k), Mathf.Lerp(a.centerY, b.centerY, k), 0)
                    : new Vector3(a.centerX, a.centerY, 0);
                tr.SetPositionAndRotation(pos, Quaternion.Euler(0, 0, rot));
                displayCenters[a.playerId] = center;
                // ゲストは重心を同期からしか分からないので、ここで補間した値を使う(ホストの重心は判定用なので、物理の値のまま)
                if (!IsHost) sword.currentCenterPosition = center;
                // ▼【変更】大きさはホストも補間した値で表示する(以前のホストは本物の値のままで、巨大化だけ位置より表示の遅延ぶん早く見えていた)。
                // ホストの本物の大きさは CaptureTruePoses で覚えてあり、物理と技の処理の前に RestoreTruePoses が戻す
                if (!sword.IsAlive) continue;
                float scale = b != null && a.scale > 0f && b.scale > 0f ? Mathf.Lerp(a.scale, b.scale, k) : a.scale;
                if (scale > 0f) tr.localScale = new Vector3(scale, scale, tr.localScale.z);
            }
        if (from.clones != null)
            foreach (var a in from.clones)
            {
                if (a == null || a.id == null) continue;
                GameObject obj = null;
                if (IsHost) { if (activeClones.TryGetValue(a.id, out var entry)) obj = entry.obj; }
                else cloneVisuals.TryGetValue(a.id, out obj);
                if (obj == null) continue;
                var b = to != null ? FindClone(to, a.id) : null;
                if (b != null && (b.x - a.x) * (b.x - a.x) + (b.y - a.y) * (b.y - a.y) > TeleportDistance * TeleportDistance) b = null;
                float k = b != null ? t : 0f;
                var tr = obj.transform;
                Vector3 pos = b != null ? new Vector3(Mathf.Lerp(a.x, b.x, k), Mathf.Lerp(a.y, b.y, k), tr.position.z) : new Vector3(a.x, a.y, tr.position.z);
                float rot = b != null ? Mathf.LerpAngle(a.rotation, b.rotation, k) : a.rotation;
                tr.SetPositionAndRotation(pos, Quaternion.Euler(0, 0, rot));
            }
    }

    // ホスト：表示用の位置に置き換える前に、剣と分身の本当の位置を覚えておく
    void CaptureTruePoses()
    {
        truePoses.Clear();
        foreach (var sword in swords.Values)
            if (sword != null) truePoses[sword.transform] = (sword.transform.position, sword.transform.rotation, sword.transform.localScale);
        foreach (var entry in activeClones.Values)
            if (entry.obj != null) truePoses[entry.obj.transform] = (entry.obj.transform.position, entry.obj.transform.rotation, entry.obj.transform.localScale);
        displayPosesApplied = true;
    }

    // ▼【新規追加】DisplayPoseDriver から FixedUpdate / Update の先頭で呼ばれる。表示用の位置に置き換えた剣と分身を本当の位置へ戻す。
    // 戻した直後に物理へ反映(SyncTransforms)しておく。こうしないと、この後の FixedUpdate で rb.position を書き換えた分が、
    // 物理ステップの開始時に「変更済みのTransform」で上書きされてしまう
    public void RestoreTruePoses()
    {
        if (!displayPosesApplied) return;
        displayPosesApplied = false;
        foreach (var pair in truePoses)
            if (pair.Key != null) { pair.Key.SetPositionAndRotation(pair.Value.pos, pair.Value.rot); pair.Key.localScale = pair.Value.scale; }
        truePoses.Clear();
        Physics2D.SyncTransforms();
    }

    // ▼【新規追加】Hostから届いた分身の一覧に合わせて、クライアント側の見た目専用オブジェクトを
    // 生成・削除する。位置・回転は即座にスナップさせず、Update()側で剣本体と同じ補間で滑らかに追従させる
    // （新規出現時だけは目標位置にスナップして、原点から一瞬で飛んでくるのを防ぐ）
    static int CloneRushPhaseOf(GameObject obj)
    {
        var clone = obj != null ? obj.GetComponent<SwordCloneProjectile>() : null;
        return clone != null ? (int)clone.Phase : 0;
    }

    void SyncClones(MultiplayerCloneState[] cloneStates, MultiplayerCloneEnd[] cloneEnds = null)
    {
        // ▼【新規追加】消えたオレ達アタックの分身：ホストと同じ消え方の演出を出してから消す
        if (cloneEnds != null)
            foreach (var end in cloneEnds)
            {
                if (end == null || end.id == null || !cloneVisuals.TryGetValue(end.id, out var visual) || visual == null) continue;
                var look = visual.GetComponent<ICloneRushLook>();
                if (look != null) look.PlayEnd((CloneRushEnd)end.kind, new Vector3(end.x, end.y, 0f), end.angle);
                var shieldLook = visual.GetComponent<ILeafShieldLook>();
                if (shieldLook != null) { visual.transform.position = new Vector3(end.x, end.y, 0f); shieldLook.PlayEnd((LeafShieldEnd)end.kind); }
                Destroy(visual);
                cloneVisuals.Remove(end.id);
                cloneSyncTargets.Remove(end.id);
            }
        var incomingIds = new HashSet<string>();
        if (cloneStates != null)
        {
            foreach (var c in cloneStates)
            {
                if (c == null || c.id == null) continue;
                incomingIds.Add(c.id);
                if (!cloneVisuals.TryGetValue(c.id, out var obj) || obj == null)
                {
                    obj = CreateCloneVisual(c.ownerId, c.color, c.spriteIndex);
                    if (obj == null) continue;
                    cloneVisuals[c.id] = obj;
                    obj.transform.position = new Vector3(c.x, c.y, 0);
                    obj.transform.rotation = Quaternion.Euler(0, 0, c.rotation);
                    // オレ達アタックの分身には、ホストと同じ演出を付ける
                    if (swords.TryGetValue(c.ownerId, out var cloneOwner))
                    {
                        if (c.phase != 0) SkillEffects.CloneRush.Attach(obj, cloneOwner);
                        // オレ達シールドの分身（段階0）には、シールドの演出を付ける
                        else SkillEffects.LeafShield.AttachOrb(obj, cloneOwner);
                    }
                }
                var rushLook = obj.GetComponent<ICloneRushLook>();
                if (rushLook != null) rushLook.SetPhase((CloneRushPhase)c.phase);
                // 色が変わった時（オレ達シールドの分身が削れた時など）は見た目に反映する
                var look = obj.GetComponent<SpriteRenderer>();
                if (look != null && look.color != c.color) look.color = c.color;
                cloneSyncTargets[c.id] = c;
            }
        }
        foreach (var id in cloneVisuals.Keys.Where(id => !incomingIds.Contains(id)).ToList())
        {
            if (cloneVisuals[id] != null) Destroy(cloneVisuals[id]);
            cloneVisuals.Remove(id);
            cloneSyncTargets.Remove(id);
        }
    }

    // ▼ 付随体の見た目は、基本的に持ち主(ownerId)のBladeスプライトをそのまま複製して作る（imageStrは
    // 全員が同じmatch設定からローカルで生成済みなので、スプライト自体をネットワーク越しに送る必要はない）。
    // 色は技ごとに異なるためSYNCで受け取る。
    // ▼【新規追加】残機モードでspriteIndexが有効な値(0以上)なら、代わりにその番号の残機の剣の形を使う
    // (装備中でない剣でも、imageStrさえ手元にあればここでSpriteを生成できる)
    GameObject CreateCloneVisual(string ownerId, Color color, int spriteIndex = -1)
    {
        if (ownerId == null || !swords.TryGetValue(ownerId, out var ownerBattle) || ownerBattle == null) return null;
        var ownerBlade = ownerBattle.transform.Find("Blade");
        var ownerSr = ownerBlade != null ? ownerBlade.GetComponent<SpriteRenderer>() : null;
        if (ownerSr == null || ownerSr.sprite == null) return null;
        Sprite sprite = (spriteIndex >= 0 ? GetLifeSprite(ownerId, spriteIndex) : null) ?? ownerSr.sprite;

        var obj = new GameObject("SwordCloneVisual");
        var sr = obj.AddComponent<SpriteRenderer>();
        sr.sprite = sprite;
        sr.color = color;
        sr.sortingLayerID = ownerSr.sortingLayerID;
        sr.sortingOrder = ownerSr.sortingOrder;
        // ▼【修正】Host側(SwordBattle.CloneRushRoutine/LeafShieldRoutine)と同じ大きさにする（SwordBattle.CloneVisualScale）
        obj.transform.localScale = Vector3.one * SwordBattle.CloneVisualScale(ownerBattle, sprite);
        return obj;
    }

    void LateUpdate()
    {
        if (config == null || Camera.main == null) return;
        var camera = Camera.main;
        Vector3 basePosition;
        if (phase == "RESULT")
        {
            // ▼【修正】ローカルのBattleCamera.StopTracking()と同じく、決着した瞬間の位置で固定する
            // (以前はここで即returnしていたため、シェイクも一切乗らなかった)
            if (!hasLockedCameraPosition)
            {
                lockedCameraPosition = camera.transform.position; hasLockedCameraPosition = true;
                finishCameraSize = camera.orthographicSize;
            }
            // ▼【新規追加】決着の一撃で倒された剣が1人ならその剣を追い、2人以上（引き分けなど）なら撃破の数字の
            // 真ん中へ寄る。スロー中も止まらないよう実時間でなめらかに動かす（揺れはこの位置を基準に乗せる）
            if (TryGetFinishFocus(camera, out Vector3 focus, out float focusSize))
            {
                float kp = 1 - Mathf.Exp(-7 * Time.unscaledDeltaTime), kz = 1 - Mathf.Exp(-6 * Time.unscaledDeltaTime);
                lockedCameraPosition = Vector3.Lerp(lockedCameraPosition, new Vector3(focus.x, focus.y, lockedCameraPosition.z), kp);
                camera.orthographicSize = Mathf.Lerp(camera.orthographicSize, focusSize, kz);
            }
            basePosition = lockedCameraPosition;
            camera.transform.position = basePosition;
        }
        else
        {
            hasLockedCameraPosition = false;
            // ▼【変更】生きている剣に加えて、撃破されてまだ消え切っていない剣と抜け殻も画角に含める
            // ステージの下へ抜けて落ちている剣は追わない（場外は映さない）
            // ▼【変更】カメラは表示用の位置の重心(displayCenters)を追う。まだ無ければ判定用の重心で代用する
            var points = swords.Values.Where(s => s.IsAlive && !IsBelowStage(s))
                .Select(s => displayCenters.TryGetValue(s.PlayerId, out var center) ? center : s.currentCenterPosition).ToList();
            extraCameraTargets.RemoveAll(target => target == null);
            foreach (var target in extraCameraTargets) points.Add(target.position);
            if (points.Count == 0) return;
            // ▼【修正】SpriteRenderer.boundsは見た目のAABBなので、キャラが回転すると
            // (独楽モードのスピンなど)対角線の分だけ見かけ上のサイズが膨らんで、
            // カメラの位置・ズームが毎フレーム細かくぐらついてしまう。BattleCamera.GetSafePositionと
            // 同じく、回転に左右されない重心(currentCenterPosition)だけで画角を決める
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            foreach (var pos in points)
            {
                minX = Mathf.Min(minX, pos.x); maxX = Mathf.Max(maxX, pos.x);
                minY = Mathf.Min(minY, pos.y); maxY = Mathf.Max(maxY, pos.y);
            }
            Bounds bounds = new Bounds(new Vector3((minX + maxX) / 2f, (minY + maxY) / 2f, 0f), Vector3.zero);
            bounds.Encapsulate(new Vector3(minX - 4f, minY - 4f, 0f));
            bounds.Encapsulate(new Vector3(maxX + 4f, maxY + 4f, 0f));
            float size = Mathf.Max(8, bounds.extents.y, bounds.extents.x / camera.aspect);
            // Reserve the upper part of the viewport for React's four health panels.
            var position = new Vector3(bounds.center.x, bounds.center.y + size * .16f, -10);
            float t = 1 - Mathf.Exp(-5 * Time.unscaledDeltaTime);
            camera.transform.position = Vector3.Lerp(camera.transform.position, position, t);
            camera.orthographicSize = Mathf.Lerp(camera.orthographicSize, size * 1.2f, t);
            basePosition = camera.transform.position;
        }
        // ▼【新規追加】ローカルのBattleCamera.LateUpdate()末尾と同じシェイク処理。BattleCameraはマルチプレイ中
        // 無効化されているため、代わりにこのマネージャー自身でTriggerShakeの値を消費する
        if (shakeDuration > 0)
        {
            float magnitude = shakeMagnitude;
            if (shakeDecays) magnitude *= Mathf.Clamp01(shakeDuration / Mathf.Max(.0001f, shakeTotal));
            if (shakeRelative) magnitude *= camera.orthographicSize;
            camera.transform.position = basePosition + (Vector3)UnityEngine.Random.insideUnitCircle * magnitude;
            shakeDuration -= Time.unscaledDeltaTime;
        }
    }

    [UnityEngine.Scripting.Preserve]
    public void FinishMultiplayer(string json)
    {
        var result = JsonUtility.FromJson<MultiplayerResult>(json);
        if (config == null || result == null || result.matchId != config.matchId || phase == "RESULT") return;
        // ▼【変更】matchEnded は決着演出(FinishPresentation)で立てる。ため込んだ残りのSYNC(決着の一撃)を再生する間に
        // 立っていると、ゲストでその一撃の音(PlayClientDamageEffect)が鳴らなくなる
        phase = "RESULT"; SwordBattle.isRoundStarted = false;
        // ▼【修正】SwordBattle.Update()は isRoundStarted/matchEnded を見た時点で即returnするため、
        // ちょうど必殺技ボタンが表示中(SP満タン)のままここに来ると、ボタンの表示を消す
        // UpdateSpecialAttackButton()が二度と呼ばれなくなり、結果画面になってもボタンが
        // 表示されたまま残ってしまっていた。Update()を止める前に明示的に隠しておく
        var firstSword = swords.Values.FirstOrDefault();
        var specialButton = firstSword != null ? firstSword.specialAttackButton : null;
        if (specialButton != null) specialButton.gameObject.SetActive(false);
        foreach (var sword in swords.Values) { sword.StopAllCoroutines(); bodies[sword.PlayerId].simulated = false; }
        // ▼【変更】見た目の決着演出は、ため込んだ残りのSYNC(決着の一撃まで)を再生し切ってから始める(PlaybackLateUpdate → FinishPresentation)。
        // 再生し切るまでは表示が決着の一撃の手前にあるので、ここで始めると数字も揺れも一撃より先に出てしまう
        finishPresentationPending = true; playback.Draining = true;
        if (playback.Count == 0) { finishPresentationPending = false; FinishPresentation(); }
    }

    void FinishPresentation()
    {
        // 以後は剣の位置を同期で動かさない(決着で跳ね上がる剣を引き戻さないように)。表示用の位置もそのまま残す
        playbackStopped = true; displayPosesApplied = false; truePoses.Clear();
        SwordBattle.matchEnded = true;
        // ▼【新規追加】決着の一撃で倒された剣は、その場で止めずにすぐ跳ね上げる（物理は止めたので、各自の画面で動かす）。
        // 決着後のカメラはこの剣を追う
        foreach (var id in finalKoTargets) if (swords.TryGetValue(id, out var fallen) && fallen != null) DefeatFlight.Launch(fallen.gameObject);
        // ▼【修正】ローカルのDefeatRoutine後半(カメラロック・シェイク・スローモーション・完全停止)と同じ決着演出。
        // カメラロック自体はLateUpdate()がphase=="RESULT"を見て自動的に行う
        // ▼【変更】決着の揺れ：以前は強さ1.2（ワールド）のまま1.5秒続いていた。画面の縦の大きさに対する割合で決め
        // （寄っても揺れが小さくならない）、最初が一番強く1.2秒かけてゆるやかに収まる揺れにする
        TriggerShake(1.2f, .12f, true, true);
        StartCoroutine(MatchEndCinematic());
    }

    IEnumerator MatchEndCinematic()
    {
        // ▼【修正】ローカルのDefeatRoutineと同じく、値を一度セットするだけだと他の剣の
        // HitStopRoutineなどがこの直後にTime.timeScaleを上書きした場合、中途半端な速度で
        // 固まる恐れがある。2.5秒間、毎フレーム押し戻すことで確実にこの値を保つ
        float holdTimer = 0f;
        while (holdTimer < 2.5f)
        {
            Time.timeScale = 0.15f;
            holdTimer += Time.unscaledDeltaTime;
            yield return null;
        }
        Time.timeScale = 0f;
    }
    [UnityEngine.Scripting.Preserve]
    public void StopMultiplayer(string json)
    {
        var msg = JsonUtility.FromJson<MultiplayerCommand>(json);
        if (Matches(msg)) StopCurrent();
    }
    bool Matches(MultiplayerCommand msg) { return config != null && msg != null && msg.matchId == config.matchId; }
    void Emit(string type, object data) { if (NetworkManager.Instance != null) NetworkManager.Instance.SendData("MP_" + type, JsonUtility.ToJson(data)); }
    void StopCurrent()
    {
        StopAllCoroutines();
        // ▼【修正】FinishMultiplayerを経ずに対戦が中断される場合(フォーフェイト・再接続など)にも、
        // 必殺技ボタンが表示中のまま残ってしまわないよう、剣を破棄する前に明示的に隠しておく
        var firstSword = swords.Values.FirstOrDefault();
        var specialButton = firstSword != null ? firstSword.specialAttackButton : null;
        if (specialButton != null) specialButton.gameObject.SetActive(false);
        foreach (var sword in swords.Values) if (sword != null) { sword.StopAllCoroutines(); sword.gameObject.SetActive(false); }
        if (arena != null) { arena.SetActive(false); Destroy(arena); }
        if (ownsSimulation) { Physics2D.simulationMode = previousSimulationMode; ownsSimulation = false; }
        swords.Clear(); bodies.Clear(); targets.Clear(); sequences.Clear(); inputTimes.Clear();
        hits.Clear(); forfeits.Clear(); invulnerable.Clear(); dashingAtStep.Clear(); syncTargets.Clear();
        fallOuts.Clear(); belowStageSteps.Clear(); hasStageBottom = false;
        ResetPlayback();
        cloneSyncTargets.Clear();
        activeClones.Clear();
        recentCloneEnds.Clear();
        foreach (var visual in cloneVisuals.Values) if (visual != null) Destroy(visual);
        cloneVisuals.Clear();
        clashSeq.Clear(); criticalHitThisTick.Clear(); critSeq.Clear();
        hitDetailsThisStep.Clear(); recentHitEvents.Clear(); killerFreezes.Clear();
        DamagePopup.ClearAll(); InkPiece.ClearAll(); DefeatGhost.ClearAll();
        extraCameraTargets.Clear(); finalKoTargets.Clear(); finalKoNumbers.Clear(); finishCameraSize = -1f;
        shakeDuration = 0f; hasLockedCameraPosition = false;
        livesModeActive = false; soloModeActive = false;
        suppressUntil.Clear();
        judgmentSeq = 0; receivedJudgmentSeq = -1; judgmentSyncCentre = Vector3.zero;
        judgmentTargets.Clear(); judgmentPending = false; judgmentStrikeAt = 0f;
        judgmentHoldAt = 0f; judgmentHoldStarted = false;
        bossPlayerId = null; judgmentVisualStart = -999f;
        EndJudgment();
        if (suppressRange != null) { Destroy(suppressRange.gameObject); suppressRange = null; }
        // 1vs3 専用HUDを片付け、隠していた元のHPバーと必殺技ボタンの位置を必ず戻す
        if (soloHudRoot != null) { soloHudRoot.SetActive(false); Destroy(soloHudRoot); soloHudRoot = null; }
        soloTrioPanels.Clear();
        RestoreUltimateButton();
        foreach (var bar in hiddenSceneBars) if (bar != null) bar.SetActive(true);
        hiddenSceneBars.Clear(); soloHudStates.Clear(); bossSpFill = null; hudFont = null;
        if (slantSprite != null)
        {
            if (slantSprite.texture != null) Destroy(slantSprite.texture);
            Destroy(slantSprite); slantSprite = null;
        }
        if (suppressRangeSprite != null)
        {
            if (suppressRangeSprite.texture != null) Destroy(suppressRangeSprite.texture);
            Destroy(suppressRangeSprite); suppressRangeSprite = null;
        }
        foreach (var label in suppressLabels.Values) if (label != null) Destroy(label.gameObject);
        suppressLabels.Clear();
        ownedSwordsByPlayer = null; spawnPositionByPlayer = null; lifeIndexByPlayer.Clear();
        foreach (var cache in lifeSpriteCache.Values)
            foreach (var sprite in cache)
            {
                if (sprite == null) continue;
                if (sprite.texture != null) Destroy(sprite.texture);
                Destroy(sprite);
            }
        lifeSpriteCache.Clear();
        config = null; rules = null; phase = "IDLE";
        Time.timeScale = 1; SwordBattle.isRoundStarted = false; SwordBattle.matchEnded = false;
        if (countdownText != null) countdownText.gameObject.SetActive(false);
        countdownText = null; countdownUiPhase = "IDLE";
        if (AudioManager.Instance != null) AudioManager.Instance.ResetSoundEffects();
    }
    void OnDestroy() { if (Active) StopCurrent(); }
}
