import { useEffect } from 'react';
import { Unity, useUnityContext } from 'react-unity-webgl';
import './BattleArena.css';

export default function BattleArena({ bridge, view, onLoadFailed }) {
  const { unityProvider, sendMessage, isLoaded, initialisationError, loadingProgression } = useUnityContext({
    // ビルドはバージョン付きのフォルダに置く。差し替えるときはここだけ変える。
    // 古いビルドを残しておけば、問題があれば戻せる。
    // ※ main と 1vs3 をマージした直後は、このビルドにマージ後のコードが入っていない。
    //    Unity で再ビルドして、新しいバージョンのパスへ向け直すこと。
    loaderUrl: '/POSE_SWORD_Unity/Builds/ver3.28/Build/ver3.28.loader.js',
    dataUrl: '/POSE_SWORD_Unity/Builds/ver3.28/Build/ver3.28.data',
    frameworkUrl: '/POSE_SWORD_Unity/Builds/ver3.28/Build/ver3.28.framework.js',
    codeUrl: '/POSE_SWORD_Unity/Builds/ver3.28/Build/ver3.28.wasm',
  });
  
  const room = view?.room;
  const matchId = room?.matchId;

  useEffect(() => {
    const interceptedSendMessage = (gameObject, methodName, param) => {
      if (typeof param === 'string' && param.includes('swordData')) {
        try {
          let data = JSON.parse(param);

          console.log("【BattleArena側】Unityに届く直前のデータ:", data);
          
          console.log(`[React -> Unity 送信データ] ${methodName}:`, data);

          const playersArray = Array.isArray(data) ? data : (data.players || [data]);
          playersArray.forEach((p, idx) => {
            const sword = p.swordData || p;
            console.log(`--- プレイヤー ${idx + 1} ---`);
            console.log("  ・名前:", sword.name);
            console.log("  ・柄 (hiltType):", sword.hiltType);
            console.log("  ・3本リスト (swords):", sword.swords);
            console.log("  ・装備インデックス (equippedIndex):", sword.equippedIndex);
          });
          console.groupEnd();

          param = JSON.stringify(data);
        } catch (e) {
          console.error("JSON parse error:", e);
        }
      }
      
      sendMessage(gameObject, methodName, param);
    };

    bridge.setSender(isLoaded ? interceptedSendMessage : null);
    
    return () => bridge.setSender(null);
  }, [bridge, isLoaded, sendMessage]);

  // ロビーに入った時点から読み込むので、試合が始まる前に失敗することもある。そのときは試合が始まってから知らせる
  useEffect(() => {
    if (initialisationError && matchId) onLoadFailed(matchId);
  }, [initialisationError, matchId, onLoadFailed]);

  // 外したら、次に置く Unity が前の Unity の準備完了を引き継がないようにする
  useEffect(() => () => bridge.unityGone(), [bridge]);


  return (
    <section className="mp-arena">
      <Unity unityProvider={unityProvider} style={{ width: '100%', height: '100%' }} tabIndex={0} />
      {/* 対戦中の表示はUnity側が持つ。ここはゲーム本体の取得中だけ（Unityがまだ動いていないため）。 */}
      {!isLoaded && <div className="mp-loading">ゲームを読み込み中… {Math.round(loadingProgression * 100)}%</div>}
    </section>
  );
}