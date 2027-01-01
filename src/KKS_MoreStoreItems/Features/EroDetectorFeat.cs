using System;
using System.Collections.Generic;
using System.Text;
using ActionGame;
using ActionGame.Chara;
using ADV;
using BepInEx.Configuration;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using KKAPI.MainGame;
using KKAPI.Utilities;
using Manager;
using SaveData;
using UniRx;
using UniRx.Triggers;
using UnityEngine;

namespace MoreShopItems.Features
{
    public class EroDetectorFeat : IFeature
    {
        private const float RecoveryPollIntervalSeconds = 0.2f;
        private const int ActiveAnimatorConfirmFrames = 3;
        private const int MaxRecoveryAttempts = 3;
        private const float StablePlaybackSeconds = 0.15f;
        private const float AnimatorStartTimeoutSeconds = 1.2f;
        private const float RecoveryRetryBackoffSeconds = 0.5f;

        private static ConfigEntry<bool> _notifyMast;
        private static ConfigEntry<bool> _notifyLesb;
        private static ConfigEntry<bool> _recoverAfterPasserby;
        private static ConfigEntry<bool> _recoverOnSameMapArrival;
        private static ConfigEntry<bool> _recoverLesbianOnSameMapArrival;
        private static ConfigEntry<bool> _recoverLesbianAfterPasserby;
        private static ConfigEntry<int> _recoveryWindowSeconds;
        private static ConfigEntry<bool> _debugLogging;

        private static string _infoTextPrefixMast = "{0}は{1}でオナニーしている";
        private static string _infoTextPrefixLesb = "{0}は{1}でレズのセックスしている";
        private static string _infoTextPrefixGeneral = "エロ活動：{0}";

        private static readonly Func<NPC, bool> _getIsDefenseSpeak = CreateDefenseSpeakGetter(out _defenseSpeakGetterAvailable);
        private static readonly bool _defenseSpeakGetterAvailable;
        private static bool _defenseSpeakGetterFailed;
        private static bool _loggedDefenseSpeakWarning;

        private static readonly Dictionary<int, PendingNotification> _pendingNotifications = new Dictionary<int, PendingNotification>();
        private static readonly Dictionary<int, NotificationKey> _lastNotified = new Dictionary<int, NotificationKey>();
        private static readonly Dictionary<int, RecoveryCandidate> _recoveryCandidates = new Dictionary<int, RecoveryCandidate>();
        private static readonly Dictionary<int, LesbianRecoveryCandidate> _lesbianRecoveryCandidates = new Dictionary<int, LesbianRecoveryCandidate>();
        private static readonly HashSet<int> _recoveringNpcIds = new HashSet<int>();

        private static ActionScene _trackedActionScene;
        private static IDisposable _actionSceneDestroySub;
        private static NPC _activeOtherPauseOwner;
        private static bool _inMapEntryActivation;
        private static int _mapGeneration;
        private static bool _hadRealEventThisMap;
        private static float _nextRecoveryPollTime;

        private enum RecoverySource
        {
            MapEntry,
            SameMapArrival
        }

        private enum RecoveryStage
        {
            Waiting,
            Confirming,
            Monitoring
        }

        private sealed class NotificationKey
        {
            public ActionControl.ResultInfo Result;
            public WaitPoint WaitPoint;
            public int ParamIndex;
            public int MotionIndex;
            public int ActionNo;
            public bool IsLesbian;

            public bool Matches(NotificationKey other)
            {
                return other != null
                    && ReferenceEquals(Result, other.Result)
                    && WaitPoint == other.WaitPoint
                    && ParamIndex == other.ParamIndex
                    && MotionIndex == other.MotionIndex
                    && ActionNo == other.ActionNo
                    && IsLesbian == other.IsLesbian;
            }
        }

        private sealed class PendingNotification
        {
            public NPC Npc;
            public Base.WaitPointData WpData;
            public ActionControl.ResultInfo Result;
            public int ActionNo;
            public bool IsLesbian;
            public int EnqueuedFrame;
            public int ActiveChecksRemaining;
        }

        private struct RecoveryCapture
        {
            public bool ShouldTrack;
            public Base.WaitPointData WpData;
            public ActionControl.ResultInfo Result;
            public int ActionNo;
        }

        private sealed class RecoveryCandidate
        {
            public RecoverySource Source;
            public NPC Npc;
            public Base.WaitPointData WpData;
            public WaitPoint WaitPoint;
            public int ParamIndex;
            public int MotionIndex;
            public ActionControl.ResultInfo Result;
            public int ActionNo;
            public string MainMotion;
            public string ElseMotion;
            public int MapGeneration;
            public int RegisteredFrame;
            public float TimerAtFadeFinished;
            public RecoveryStage Stage;
            public float AttemptTimer;
            public float SampleTimer = -1f;
            public float SampleNormalizedTime;
            public bool PausedOthers;
            public int Attempts;
            public float NextAttemptUnscaledTime;
            public string LastBlockReason;
        }

        private sealed class LesbianRecoveryCandidate
        {
            public RecoverySource Source;
            public NPC MainNpc;
            public NPC SubNpc;
            public WaitPoint WaitPoint;
            public int ParamIndex;
            public int MotionIndex;
            public ActionControl.ResultInfo MainResult;
            public ActionControl.ResultInfo SubResult;
            public int MainActionNo;
            public string BaseMotion;
            public int MapGeneration;
            public int RegisteredFrame;
            public float TimerAtFadeFinished;
            public RecoveryStage Stage;
            public int ConfirmFramesRemaining;
            public string LastBlockReason;
        }

        private static Func<NPC, bool> CreateDefenseSpeakGetter(out bool available)
        {
            try
            {
                var getter = AccessTools.PropertyGetter(typeof(NPC), "_isDefenseSpeak");
                if (getter != null)
                {
                    var del = (Func<NPC, bool>)Delegate.CreateDelegate(typeof(Func<NPC, bool>), getter, false);
                    if (del != null)
                    {
                        available = true;
                        return del;
                    }

                    available = true;
                    return npc => npc != null && (bool)getter.Invoke(npc, null);
                }
            }
            catch
            {
            }

            available = false;
            return null;
        }

        private static bool CanUseDefenseSpeakGetter()
        {
            return _defenseSpeakGetterAvailable && !_defenseSpeakGetterFailed && _getIsDefenseSpeak != null;
        }

        private static bool IsDefenseSpeak(NPC npc)
        {
            if (npc == null) return true;
            if (!CanUseDefenseSpeakGetter()) return false;
            try
            {
                return _getIsDefenseSpeak(npc);
            }
            catch (Exception e)
            {
                _defenseSpeakGetterFailed = true;
                _recoveryCandidates.Clear();
                if (!_loggedDefenseSpeakWarning)
                {
                    _loggedDefenseSpeakWarning = true;
                    MoreShopItemsPlugin.Logger?.LogWarning($"Failed to read NPC._isDefenseSpeak; passerby masturbation recovery disabled: {e.Message}");
                }
                return true;
            }
        }

        private static void DebugLog(string message)
        {
            if (_debugLogging != null && _debugLogging.Value)
                MoreShopItemsPlugin.Logger?.LogInfo($"[EroDetector] {message}");
        }

        private static string FormatNpcTag(NPC npc)
        {
            if (npc == null) return "null";
            var name = npc.charaData?.Name?.Trim() ?? npc.name;
            return $"{name}#{npc.GetInstanceID()}(map={npc.mapNo},act={npc.AI?.actionNo})";
        }

        private static string FormatOtherPeople(NPC npc)
        {
            var others = npc?.otherPeopleList;
            if (others == null || others.Count == 0) return "none";
            var sb = new StringBuilder();
            for (var i = 0; i < others.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var o = others[i];
                if (o == null)
                {
                    sb.Append("null");
                    continue;
                }
                var kind = o is Fix ? "Fix" : (o is NPC ? "NPC" : o.GetType().Name);
                sb.Append($"{kind}:{o.charaData?.Name?.Trim() ?? o.name}#{o.GetInstanceID()}(map={o.mapNo},active={o.isActive})");
            }
            return sb.ToString();
        }

        public bool ApplyFeature(ref CompositeDisposable disp, MoreShopItemsPlugin inst)
        {
            const string itemName = "Ero Detection App";

            disp.Add(StoreApi.RegisterShopItem(
                itemId: MoreShopItemsPlugin.DetectorItemId,
                itemName: itemName,
                explaination: "A phone app that notifies you about erotic activities happening around the island. It's fully automatic and gives estimated locations. Further upgrade lets you see who and what is being done",
                shopType: StoreApi.ShopType.NightOnly,
                itemBackground: StoreApi.ShopBackground.Yellow,
                itemCategory: 3,
                stock: 2,
                resetsDaily: false,
                cost: 200,
                sort: 500,
                numText: "{0} available upgrades"));

            disp.Add(Harmony.CreateAndPatchAll(typeof(EroDetectorFeat)));

            _notifyMast = inst.Config.Bind(itemName, "Notification on masturbation", true, "If the item is purchased, show a notification whenever any NPC starts a masturbation action.");
            _notifyLesb = inst.Config.Bind(itemName, "Notification on lesbian", true, "If the item is purchased, show a notification whenever any NPC starts a lesbian action.");
            _recoverAfterPasserby = inst.Config.Bind(itemName, "Recover masturbation when passersby leave", true, "If an NPC already at a masturbation spot falls back to idle because another NPC is passing through the map on entry, allow her to start masturbating once those passersby leave.");
            _recoverOnSameMapArrival = inst.Config.Bind(itemName, "Recover masturbation on same-map arrival", true, "If an NPC arrives at a masturbation spot while you are already on that map and falls back to idle, allow her to start masturbating once no other NPCs are present and you are not blocking her sight.");
            _recoverLesbianOnSameMapArrival = inst.Config.Bind(itemName, "Recover lesbian on same-map arrival", true, "If two NPCs meet for a lesbian action while you are already on that map and fall back to sitting/chatting, allow them to start once no third NPC is present and neither sees you.");
            _recoverLesbianAfterPasserby = inst.Config.Bind(itemName, "Recover lesbian when passersby leave", true, "On map entry, allow a waiting pair to start after other NPCs leave if neither partner sees you.");
            _recoveryWindowSeconds = inst.Config.Bind(itemName, "Passerby recovery window (seconds)", 0, new ConfigDescription("How long (in AI action seconds after fade finishes) to wait for passersby to leave before giving up recovery. 0 = wait until the current action naturally ends.", new AcceptableValueRange<int>(0, 300)));
            _debugLogging = inst.Config.Bind(itemName, "Debug logging", false, "Write concise diagnostic logs for masturbation/lesbian detection and passerby recovery to BepInEx/LogOutput.log.");

            if (!_defenseSpeakGetterAvailable && !_loggedDefenseSpeakWarning)
            {
                _loggedDefenseSpeakWarning = true;
                MoreShopItemsPlugin.Logger?.LogWarning("Could not bind NPC._isDefenseSpeak getter; passerby masturbation recovery will be disabled.");
            }

            if (TranslationHelper.AutoTranslatorInstalled)
            {
                TranslationHelper.TranslateAsync(_infoTextPrefixGeneral, s =>
                {
                    if (s.Contains("{0}")) _infoTextPrefixGeneral = s;
                    else MoreShopItemsPlugin.Logger.LogWarning($"Invalid format of translation of {_infoTextPrefixGeneral} -> {s}");
                });
                TranslationHelper.TranslateAsync(_infoTextPrefixMast, s =>
                {
                    if (s.Contains("{0}") && s.Contains("{1}")) _infoTextPrefixMast = s;
                    else MoreShopItemsPlugin.Logger.LogWarning($"Invalid format of translation of {_infoTextPrefixMast} -> {s}");
                });
                TranslationHelper.TranslateAsync(_infoTextPrefixLesb, s =>
                {
                    if (s.Contains("{0}") && s.Contains("{1}")) _infoTextPrefixLesb = s;
                    else MoreShopItemsPlugin.Logger.LogWarning($"Invalid format of translation of {_infoTextPrefixLesb} -> {s}");
                });
            }

            return true;
        }

        private static ActionScene EnsureScene()
        {
            if (!ActionScene.initialized || ActionScene.instance == null)
            {
                if (_trackedActionScene != null || _pendingNotifications.Count > 0 || _lastNotified.Count > 0 || _recoveryCandidates.Count > 0 || _lesbianRecoveryCandidates.Count > 0 || _activeOtherPauseOwner != null)
                    ResetAllState();
                return null;
            }

            var actScene = ActionScene.instance;
            if (!ReferenceEquals(_trackedActionScene, actScene))
            {
                ResetAllState();
                _trackedActionScene = actScene;
                _actionSceneDestroySub = actScene.OnDestroyAsObservable().Subscribe(_ => ResetAllState());
            }

            return actScene;
        }

        internal static void OnUpdate()
        {
            var actScene = EnsureScene();
            if (actScene == null) return;

            if (actScene.isEventNow)
            {
                _hadRealEventThisMap = true;
                if (_recoveryCandidates.Count > 0 || _lesbianRecoveryCandidates.Count > 0)
                {
                    DebugLog($"Clear {_recoveryCandidates.Count} mast + {_lesbianRecoveryCandidates.Count} lesb recovery candidate(s): isEventNow=true");
                    _recoveryCandidates.Clear();
                    _lesbianRecoveryCandidates.Clear();
                }
            }

            if (_pendingNotifications.Count > 0)
                ProcessPendingNotifications(actScene);

            if (_recoveryCandidates.Count > 0 || _lesbianRecoveryCandidates.Count > 0)
            {
                var hasConfirming = false;
                foreach (var c in _recoveryCandidates.Values)
                {
                    if (c.Stage == RecoveryStage.Confirming)
                    {
                        hasConfirming = true;
                        break;
                    }
                }
                if (!hasConfirming)
                {
                    foreach (var c in _lesbianRecoveryCandidates.Values)
                    {
                        if (c.Stage == RecoveryStage.Confirming)
                        {
                            hasConfirming = true;
                            break;
                        }
                    }
                }

                if (hasConfirming || Time.unscaledTime >= _nextRecoveryPollTime)
                {
                    _nextRecoveryPollTime = Time.unscaledTime + RecoveryPollIntervalSeconds;
                    if (_recoveryCandidates.Count > 0)
                        ProcessRecoveryCandidates(actScene);
                    if (_lesbianRecoveryCandidates.Count > 0)
                        ProcessLesbianRecoveryCandidates(actScene);
                }
            }
        }

        private static void ResetAllState()
        {
            _actionSceneDestroySub?.Dispose();
            _actionSceneDestroySub = null;
            _trackedActionScene = null;
            _activeOtherPauseOwner = null;
            _pendingNotifications.Clear();
            _lastNotified.Clear();
            _recoveryCandidates.Clear();
            _lesbianRecoveryCandidates.Clear();
            _recoveringNpcIds.Clear();
            _inMapEntryActivation = false;
            _hadRealEventThisMap = false;
            _mapGeneration++;
        }

        private static void ClearNpcTracking(NPC npc, string reason)
        {
            if (npc == null) return;
            var id = npc.GetInstanceID();
            _pendingNotifications.Remove(id);
            _lastNotified.Remove(id);
            if (_recoveryCandidates.TryGetValue(id, out var previous))
            {
                _recoveryCandidates.Remove(id);
                DebugLog($"End recovery({previous.Source}) {FormatNpcTag(npc)}: {reason} stage={previous.Stage} oldAct={previous.ActionNo} wp={previous.WaitPoint?.ID} lastBlock={previous.LastBlockReason ?? "none"}");
            }
            if (_lesbianRecoveryCandidates.Remove(id))
                DebugLog($"Drop lesbian recovery {FormatNpcTag(npc)}: {reason}");
            if (_lesbianRecoveryCandidates.Count > 0)
            {
                List<int> subMatches = null;
                foreach (var kv in _lesbianRecoveryCandidates)
                {
                    if (kv.Value != null && kv.Value.SubNpc == npc)
                    {
                        if (subMatches == null) subMatches = new List<int>();
                        subMatches.Add(kv.Key);
                    }
                }
                if (subMatches != null)
                {
                    for (var i = 0; i < subMatches.Count; i++)
                    {
                        if (_lesbianRecoveryCandidates.Remove(subMatches[i]))
                            DebugLog($"Drop lesbian recovery (sub={FormatNpcTag(npc)}): {reason}");
                    }
                }
            }
        }

        private static bool IsRecoverySourceEnabled(RecoverySource source)
        {
            return source == RecoverySource.MapEntry
                ? (_recoverAfterPasserby != null && _recoverAfterPasserby.Value)
                : (_recoverOnSameMapArrival != null && _recoverOnSameMapArrival.Value);
        }

        private static bool HasActiveOtherPauseConflict(ActionScene actScene, NPC self)
        {
            var owner = _activeOtherPauseOwner;
            if (owner == null || owner == self) return false;
            if (!owner.isActive || (!owner.isOnanism && !owner.isLesbian))
            {
                _activeOtherPauseOwner = null;
                return false;
            }
            if (actScene != null && actScene.otherPauseNPC != owner)
            {
                _activeOtherPauseOwner = null;
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ActionScene), nameof(ActionScene.OtherAIPause))]
        private static void OtherAIPausePostfix(NPC npc, bool stop)
        {
            _activeOtherPauseOwner = stop ? npc : null;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ActionMap), "CharaSetting")]
        private static void CharaSettingPrefix()
        {
            EnsureScene();
            _inMapEntryActivation = true;
            _mapGeneration++;
            _hadRealEventThisMap = false;
            _recoveryCandidates.Clear();
            _lesbianRecoveryCandidates.Clear();
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(ActionMap), "CharaSetting")]
        private static void CharaSettingFinalizer()
        {
            _inMapEntryActivation = false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ActionScene), nameof(ActionScene.SetAllCharaActive))]
        private static void SetAllCharaActivePrefix(bool isActive)
        {
            EnsureScene();
            if (!isActive) return;
            _inMapEntryActivation = true;
            _mapGeneration++;
            _hadRealEventThisMap = false;
            _recoveryCandidates.Clear();
            _lesbianRecoveryCandidates.Clear();
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(ActionScene), nameof(ActionScene.SetAllCharaActive))]
        private static void SetAllCharaActiveFinalizer(bool isActive)
        {
            if (isActive)
                _inMapEntryActivation = false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Base), nameof(Base.wpData), MethodType.Setter)]
        private static void WaitPointDataChangedHook(Base __instance, Base.WaitPointData value)
        {
            if (!(__instance is NPC npc)) return;

            if (value == null)
            {
                ClearNpcTracking(npc, "wpData=null");
                return;
            }

            if (!ReferenceEquals(npc.wpData, value)) return;

            if (_notifyLesb != null && _notifyLesb.Value && npc.AI != null && npc.AI.actionNo == 27
                && !_recoveringNpcIds.Contains(npc.GetInstanceID()))
                EnqueueNotification(npc, value, true);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(NPC), nameof(NPC.SetWaitPoint))]
        private static void NpcSetWaitPointPostfix(NPC __instance, Base.WaitPointData wpData)
        {
            if (__instance == null) return;

            if (wpData == null)
            {
                if (__instance.wpData == null)
                    ClearNpcTracking(__instance, "SetWaitPoint(null)");
                return;
            }

            if (!ReferenceEquals(__instance.wpData, wpData)) return;

            var ai = __instance.AI;
            if (ai == null || !IsMasturbationAction(ai.actionNo)) return;

            var id = __instance.GetInstanceID();
            if (_recoveryCandidates.TryGetValue(id, out var existing)
                && existing.MapGeneration == _mapGeneration
                && ReferenceEquals(ai.result, existing.Result)
                && wpData.wp == existing.WaitPoint
                && wpData.paramIndex == existing.ParamIndex
                && wpData.motionIndex == existing.MotionIndex
                && ai.actionNo == existing.ActionNo)
            {
                existing.WpData = wpData;
            }
            else if (!_inMapEntryActivation
                && _recoverOnSameMapArrival != null
                && _recoverOnSameMapArrival.Value
                && CanUseDefenseSpeakGetter()
                && !_recoveringNpcIds.Contains(id))
            {
                TryRegisterSameMapArrivalCandidate(__instance, wpData);
            }

            if (_notifyMast != null && _notifyMast.Value && !_recoveryCandidates.ContainsKey(id))
                EnqueueNotification(__instance, wpData, false);
        }

        private static void TryRegisterSameMapArrivalCandidate(NPC npc, Base.WaitPointData wpData)
        {
            var actScene = EnsureScene();
            if (actScene == null || actScene.Player == null || actScene.Map == null) return;
            if (actScene.isEventNow) return;
            if (actScene.Cycle != null && actScene.Cycle.isActionEnd) return;

            var ai = npc.AI;
            if (!npc.isActive
                || !npc.isArrival
                || ai == null
                || ai.result == null
                || !ai.isArrival
                || ai.target != null
                || npc.motion == null
                || npc.mapNo != actScene.Map.no
                || wpData.wp == null
                || wpData.wp.chara != npc)
            {
                return;
            }

            if (IsDefenseSpeak(npc) || npc.isOnanismInSight) return;

            if (npc.isOnanism)
            {
                if (!IsAnimatorPlayingMotion(npc, wpData.motion?.motion))
                    DebugLog($"SameMapArrival logic=main but animator not in {wpData.motion?.motion}: {FormatNpcTag(npc)}");
                return;
            }

            if (npc.isOtherPeople && !HasOnlyTransientOtherNPCs(npc, actScene.Player.chaser))
            {
                DebugLog($"SameMapArrival skip capture {FormatNpcTag(npc)} gen={_mapGeneration}: non-transient others=[{FormatOtherPeople(npc)}]");
                return;
            }

            var motion = wpData.motion;
            var mainMotion = motion?.motion;
            var elseMotion = motion?.motionElse?.motion;
            if (string.IsNullOrEmpty(mainMotion)
                || string.IsNullOrEmpty(elseMotion)
                || elseMotion == mainMotion
                || npc.motion.state != elseMotion)
            {
                DebugLog($"SameMapArrival fallback mismatch {FormatNpcTag(npc)} gen={_mapGeneration}: state={npc.motion.state} main={mainMotion} else={elseMotion}");
                return;
            }

            RegisterRecoveryCandidate(RecoverySource.SameMapArrival, npc, wpData, ai.result, ai.actionNo, mainMotion, elseMotion);
        }

        private static void RegisterRecoveryCandidate(
            RecoverySource source,
            NPC npc,
            Base.WaitPointData wpData,
            ActionControl.ResultInfo result,
            int actionNo,
            string mainMotion,
            string elseMotion)
        {
            var id = npc.GetInstanceID();
            _pendingNotifications.Remove(id);
            _recoveryCandidates[id] = new RecoveryCandidate
            {
                Source = source,
                Npc = npc,
                WpData = wpData,
                WaitPoint = wpData.wp,
                ParamIndex = wpData.paramIndex,
                MotionIndex = wpData.motionIndex,
                Result = result,
                ActionNo = actionNo,
                MainMotion = mainMotion,
                ElseMotion = elseMotion,
                MapGeneration = _mapGeneration,
                RegisteredFrame = Time.frameCount,
                TimerAtFadeFinished = -1f,
                Stage = RecoveryStage.Waiting,
                Attempts = 0,
                NextAttemptUnscaledTime = 0f,
                LastBlockReason = null
            };
            DebugLog($"Registered recovery({source}) {FormatNpcTag(npc)} gen={_mapGeneration} wp={wpData.wp?.ID} main={mainMotion} else={elseMotion} timer={npc.AI?.actionTimer:F1}/{result?.actionTime:F1} others=[{FormatOtherPeople(npc)}]");
        }

        private static bool IsLesbianRecoveryEnabled(RecoverySource source)
        {
            var setting = source == RecoverySource.MapEntry ? _recoverLesbianAfterPasserby : _recoverLesbianOnSameMapArrival;
            return setting != null && setting.Value && CanUseDefenseSpeakGetter();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(NPC), nameof(NPC.SetTalker))]
        private static void NpcSetTalkerPostfix(NPC __instance)
        {
            if (_inMapEntryActivation || __instance == null || !__instance.isActive || __instance.AI == null) return;
            if (!(__instance.AI.target is NPC mainNpc) || mainNpc == null) return;
            if (__instance.AI.actionNo != 27)
            {
                if (_debugLogging != null && _debugLogging.Value)
                    DebugLog($"NPC conversation {FormatNpcTag(__instance)} target={FormatNpcTag(mainNpc)}");
                return;
            }
            TryRegisterLesbianRecovery(RecoverySource.SameMapArrival, mainNpc, __instance);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(NPC), nameof(NPC.SetListener))]
        private static void NpcSetListenerPostfix(NPC __instance)
        {
            if (_inMapEntryActivation || __instance == null || __instance.AI == null) return;
            var actionNo = __instance.AI.actionNo;
            if (actionNo != 26 && actionNo != 53) return;
            var subNpc = __instance.AI.TargetReceiver(p => p.actionNo == 27 && p.isArrival);
            if (subNpc != null)
                TryRegisterLesbianRecovery(RecoverySource.SameMapArrival, __instance, subNpc);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ActionMap), "CharaSetting")]
        private static void CharaSettingPostfix()
        {
            CaptureLesbianPairsOnEntry();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ActionScene), nameof(ActionScene.SetAllCharaActive))]
        private static void SetAllCharaActivePostfix(bool isActive)
        {
            if (isActive) CaptureLesbianPairsOnEntry();
        }

        private static void CaptureLesbianPairsOnEntry()
        {
            if (!IsLesbianRecoveryEnabled(RecoverySource.MapEntry)) return;
            var scene = EnsureScene();
            if (scene == null || scene.Player == null || scene.Map == null || scene.isEventNow
                || !scene.Player.isLesMotionPlay || scene.npcList == null) return;

            foreach (var sub in scene.npcList)
            {
                if (sub == null || !sub.isActive || sub.mapNo != scene.Map.no || sub.AI == null
                    || !sub.AI.isArrival || !(sub.AI.target is NPC main) || main == null) continue;
                if (sub.AI.actionNo != 27)
                {
                    if (sub.motion != null && sub.isTalking && _debugLogging != null && _debugLogging.Value)
                        DebugLog($"MapEntry NPC conversation {FormatNpcTag(sub)} target={FormatNpcTag(main)}");
                    continue;
                }
                if (sub.wpData != null) continue;
                if (sub.otherPeopleList.Count <= 1 || !HasOnlyTransientOtherNPCs(sub, scene.Player.chaser)
                    || !HasOnlyTransientOtherNPCs(main, scene.Player.chaser))
                {
                    DebugLog($"MapEntry skip pair {FormatNpcTag(sub)} target={FormatNpcTag(main)} others=[{FormatOtherPeople(sub)}]");
                    continue;
                }
                TryRegisterLesbianRecovery(RecoverySource.MapEntry, main, sub);
            }
        }

        private static void TryRegisterLesbianRecovery(RecoverySource source, NPC mainNpc, NPC subNpc)
        {
            if (!IsLesbianRecoveryEnabled(source) || mainNpc == null || subNpc == null
                || mainNpc.AI == null || subNpc.AI == null) return;

            var actScene = EnsureScene();
            if (actScene == null || actScene.Player == null || actScene.Map == null || actScene.isEventNow
                || (actScene.Cycle != null && actScene.Cycle.isActionEnd)) return;
            if (mainNpc.mapNo != actScene.Map.no || subNpc.mapNo != mainNpc.mapNo) return;

            var actionNo = mainNpc.AI.actionNo;
            var wp = mainNpc.wpData;
            if ((actionNo != 26 && actionNo != 53) || subNpc.AI.actionNo != 27
                || mainNpc.AI.result == null || subNpc.AI.result == null
                || !mainNpc.isActive || !subNpc.isActive || !mainNpc.AI.isArrival || !subNpc.AI.isArrival
                || mainNpc.AI.target != null || subNpc.AI.target != mainNpc
                || mainNpc.AI.TargetReceiver(p => p.actionNo == 27 && p.isArrival) != subNpc
                || wp == null || wp.wp == null || wp.wp.chara != mainNpc || subNpc.wpData != null
                || mainNpc.motion == null || subNpc.motion == null)
            {
                DebugLog($"Skip lesbian recovery({source}) main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)} aiArr={mainNpc.AI.isArrival}/{subNpc.AI.isArrival} wpOwner={wp?.wp?.chara == mainNpc} subWp={subNpc.wpData != null}");
                return;
            }

            var baseMotion = wp.motion?.motion;
            if (string.IsNullOrEmpty(baseMotion) || mainNpc.motion.state == baseMotion) return;

            var mainId = mainNpc.GetInstanceID();
            if (_recoveringNpcIds.Contains(mainId) || _recoveringNpcIds.Contains(subNpc.GetInstanceID())) return;
            if (_lesbianRecoveryCandidates.TryGetValue(mainId, out var existing)
                && existing.MapGeneration == _mapGeneration
                && existing.SubNpc == subNpc
                && existing.WaitPoint == mainNpc.wpData.wp
                && existing.ParamIndex == mainNpc.wpData.paramIndex
                && existing.MotionIndex == mainNpc.wpData.motionIndex
                && ReferenceEquals(existing.MainResult, mainNpc.AI.result)
                && ReferenceEquals(existing.SubResult, subNpc.AI.result))
            {
                return;
            }

            _lesbianRecoveryCandidates[mainId] = new LesbianRecoveryCandidate
            {
                Source = source,
                MainNpc = mainNpc,
                SubNpc = subNpc,
                WaitPoint = mainNpc.wpData.wp,
                ParamIndex = mainNpc.wpData.paramIndex,
                MotionIndex = mainNpc.wpData.motionIndex,
                MainResult = mainNpc.AI.result,
                SubResult = subNpc.AI.result,
                MainActionNo = actionNo,
                BaseMotion = baseMotion,
                MapGeneration = _mapGeneration,
                RegisteredFrame = Time.frameCount,
                TimerAtFadeFinished = -1f,
                Stage = RecoveryStage.Waiting,
                ConfirmFramesRemaining = 0,
                LastBlockReason = null
            };
            DebugLog($"Registered lesbian recovery({source}) states={mainNpc.motion.state}/{subNpc.motion.state} main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)} gen={_mapGeneration} wp={mainNpc.wpData.wp.ID} motion={baseMotion} others=[{FormatOtherPeople(mainNpc)}]");
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(NPC), nameof(NPC.PlayAnimation))]
        private static void NpcPlayAnimationPrefix(NPC __instance, out RecoveryCapture __state)
        {
            __state = default;

            if (!_inMapEntryActivation
                || _recoverAfterPasserby == null
                || !_recoverAfterPasserby.Value
                || !CanUseDefenseSpeakGetter()
                || __instance == null)
            {
                return;
            }

            var npcId = __instance.GetInstanceID();
            if (_recoveringNpcIds.Contains(npcId)) return;

            var actScene = EnsureScene();
            if (actScene == null || actScene.Player == null || actScene.Map == null) return;
            if (actScene.isEventNow) return;

            var ai = __instance.AI;
            var wpData = __instance.wpData;
            if (ai == null || !IsMasturbationAction(ai.actionNo)) return;

            if (__instance.mapNo != actScene.Map.no) return;

            if (!__instance.isActive
                || !__instance.isArrival
                || !ai.isArrival
                || ai.result == null
                || ai.target != null
                || __instance.motion == null
                || wpData == null
                || wpData.wp == null
                || wpData.wp.chara != __instance)
            {
                DebugLog($"MapEntry skip capture {FormatNpcTag(__instance)} gen={_mapGeneration}: active={__instance.isActive} baseArr={__instance.isArrival} aiArr={ai.isArrival} targetNull={ai.target == null} wpOwn={wpData?.wp?.chara == __instance}");
                return;
            }

            if (!actScene.Player.isOnanismMotionPlay || IsDefenseSpeak(__instance) || __instance.isOnanismInSight)
            {
                DebugLog($"MapEntry skip capture {FormatNpcTag(__instance)} gen={_mapGeneration}: playFlag={actScene.Player.isOnanismMotionPlay} def={IsDefenseSpeak(__instance)} inSight={__instance.isOnanismInSight}");
                return;
            }

            if (!__instance.isOtherPeople) return;

            if (!HasOnlyTransientOtherNPCs(__instance, actScene.Player.chaser))
            {
                DebugLog($"MapEntry skip capture {FormatNpcTag(__instance)} gen={_mapGeneration}: non-transient others=[{FormatOtherPeople(__instance)}]");
                return;
            }

            __state = new RecoveryCapture
            {
                ShouldTrack = true,
                WpData = wpData,
                Result = ai.result,
                ActionNo = ai.actionNo
            };
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(NPC), nameof(NPC.PlayAnimation))]
        private static void NpcPlayAnimationPostfix(NPC __instance, RecoveryCapture __state)
        {
            if (__instance == null || __instance.AI == null) return;

            var wpData = __instance.wpData;
            if (wpData == null || !IsMasturbationAction(__instance.AI.actionNo)) return;

            var id = __instance.GetInstanceID();
            if (_recoveringNpcIds.Contains(id)) return;
            if (_recoveryCandidates.TryGetValue(id, out var tracked)
                && tracked.MapGeneration == _mapGeneration
                && ReferenceEquals(tracked.Result, __instance.AI.result)
                && tracked.WaitPoint == wpData.wp && tracked.ParamIndex == wpData.paramIndex
                && tracked.MotionIndex == wpData.motionIndex)
            {
                if (tracked.Stage == RecoveryStage.Waiting && __instance.isOnanism)
                    BeginPlaybackCheck(tracked, __instance);
                return;
            }
            if (__instance.isOnanism)
            {
                if (_notifyMast != null && _notifyMast.Value)
                    EnqueueNotification(__instance, wpData, false);
                return;
            }

            if (__state.ShouldTrack
                && ReferenceEquals(wpData, __state.WpData)
                && ReferenceEquals(__instance.AI.result, __state.Result)
                && __instance.AI.actionNo == __state.ActionNo)
            {
                var motion = wpData.motion;
                var mainMotion = motion?.motion;
                var elseMotion = motion?.motionElse?.motion;
                if (!string.IsNullOrEmpty(mainMotion)
                    && !string.IsNullOrEmpty(elseMotion)
                    && elseMotion != mainMotion
                    && __instance.motion.state == elseMotion)
                {
                    RegisterRecoveryCandidate(RecoverySource.MapEntry, __instance, wpData, __state.Result, __state.ActionNo, mainMotion, elseMotion);
                }
                else
                {
                    DebugLog($"MapEntry fallback mismatch {FormatNpcTag(__instance)} gen={_mapGeneration}: state={__instance.motion.state} main={mainMotion} else={elseMotion}");
                }
            }
            else if (__instance.isActive && !_inMapEntryActivation && !_recoveryCandidates.ContainsKey(id))
            {
                var actScene = ActionScene.initialized ? ActionScene.instance : null;
                DebugLog($"PlayAnimation non-masturbation {FormatNpcTag(__instance)} state={__instance.motion?.state} playFlag={actScene?.Player?.isOnanismMotionPlay} def={IsDefenseSpeak(__instance)} others=[{FormatOtherPeople(__instance)}]");
            }
        }

        private static bool IsMasturbationAction(int actionNo)
        {
            return actionNo == 4 || actionNo == 54;
        }

        private static bool HasOnlyTransientOtherNPCs(NPC npc, NPC playerChaser)
        {
            var others = npc.otherPeopleList;
            if (others == null || others.Count == 0) return false;

            for (var i = 0; i < others.Count; i++)
            {
                var other = others[i];
                if (!(other is NPC otherNpc)) return false;
                if (playerChaser != null && otherNpc == playerChaser) return false;
            }

            return true;
        }

        private static void EnqueueNotification(NPC npc, Base.WaitPointData wpData, bool isLesbian)
        {
            if (npc == null || wpData == null || npc.AI == null) return;

            var id = npc.GetInstanceID();
            _pendingNotifications[id] = new PendingNotification
            {
                Npc = npc,
                WpData = wpData,
                Result = npc.AI.result,
                ActionNo = npc.AI.actionNo,
                IsLesbian = isLesbian,
                EnqueuedFrame = Time.frameCount,
                ActiveChecksRemaining = ActiveAnimatorConfirmFrames
            };
        }

        private static void ProcessPendingNotifications(ActionScene actScene)
        {
            if (actScene.Map == null || !SingletonInitializer<InformationUI>.initialized) return;

            var keys = new List<int>(_pendingNotifications.Keys);
            for (var i = 0; i < keys.Count; i++)
            {
                var id = keys[i];
                if (!_pendingNotifications.TryGetValue(id, out var pending)) continue;
                if (Time.frameCount <= pending.EnqueuedFrame) continue;

                var npc = pending.Npc;
                if (npc == null || npc.AI == null || npc.wpData == null || !ReferenceEquals(npc.wpData, pending.WpData) || !ReferenceEquals(npc.AI.result, pending.Result))
                {
                    _pendingNotifications.Remove(id);
                    continue;
                }

                if (pending.IsLesbian)
                {
                    if (_notifyLesb == null || !_notifyLesb.Value)
                    {
                        _pendingNotifications.Remove(id);
                        continue;
                    }

                    if (!IsValidLesbianPair(npc))
                    {
                        _pendingNotifications.Remove(id);
                        continue;
                    }

                    if (npc.isActive)
                    {
                        if (Manager.Scene.IsNowLoadingFade)
                            continue;

                        var expectedSubMotion = npc.wpData.motion?.motion + "_sub";
                        var main = npc.AI.target as NPC;
                        if (main == null || !main.isActive || !IsAnimatorPlayingMotion(main, npc.wpData.motion?.motion)
                            || !IsAnimatorPlayingMotion(npc, expectedSubMotion))
                        {
                            if (pending.ActiveChecksRemaining > 0)
                            {
                                pending.ActiveChecksRemaining--;
                                continue;
                            }

                            _pendingNotifications.Remove(id);
                            continue;
                        }
                    }

                    _pendingNotifications.Remove(id);
                    TryEmitNotification(actScene, npc, pending, true);
                }
                else
                {
                    if (_notifyMast == null || !_notifyMast.Value)
                    {
                        _pendingNotifications.Remove(id);
                        continue;
                    }

                    if (!npc.AI.isArrival
                        || !IsMasturbationAction(npc.AI.actionNo)
                        || !npc.isOnanism
                        || npc.isOtherPeople
                        || IsDefenseSpeak(npc)
                        || npc.wpData.wp == null
                        || npc.wpData.wp.chara != npc)
                    {
                        if (npc.isOtherPeople)
                            DebugLog($"Suppress notify {FormatNpcTag(npc)}: isOtherPeople=[{FormatOtherPeople(npc)}]");
                        _pendingNotifications.Remove(id);
                        continue;
                    }

                    if (npc.isActive)
                    {
                        if (Manager.Scene.IsNowLoadingFade)
                            continue;

                        var expectedMotion = npc.wpData.motion?.motion;
                        if (npc.animator == null || !npc.animator.isActiveAndEnabled || npc.animator.IsInTransition(0)
                            || !npc.animator.GetCurrentAnimatorStateInfo(0).IsName(expectedMotion))
                        {
                            if (pending.ActiveChecksRemaining > 0)
                            {
                                pending.ActiveChecksRemaining--;
                                continue;
                            }

                            _pendingNotifications.Remove(id);
                            continue;
                        }
                    }

                    _pendingNotifications.Remove(id);
                    TryEmitNotification(actScene, npc, pending, false);
                }
            }
        }

        private static bool IsValidLesbianPair(NPC subNpc)
        {
            if (subNpc == null || !subNpc.isLesbian || subNpc.AI == null || subNpc.AI.actionNo != 27 || subNpc.wpData == null)
                return false;

            var mainNpc = subNpc.AI.target as NPC;
            if (mainNpc == null || mainNpc.AI == null || !mainNpc.isArrival)
                return false;

            if (mainNpc.mapNo != subNpc.mapNo)
                return false;

            if (mainNpc.AI.actionNo != 26 && mainNpc.AI.actionNo != 53)
                return false;

            if (mainNpc.wpData == null || !ReferenceEquals(mainNpc.wpData, subNpc.wpData))
                return false;

            var baseMotion = mainNpc.wpData.motion?.motion;
            if (string.IsNullOrEmpty(baseMotion))
                return false;

            if (mainNpc.motion == null || subNpc.motion == null)
                return false;

            if (mainNpc.motion.state != baseMotion || subNpc.motion.state != baseMotion + "_sub")
                return false;

            return true;
        }

        private static bool IsAnimatorPlayingMotion(NPC npc, string motionName)
        {
            if (string.IsNullOrEmpty(motionName)) return false;
            var anim = npc.animator;
            if (anim == null || !anim.isActiveAndEnabled) return false;

            var cur = anim.GetCurrentAnimatorStateInfo(0);
            if (cur.IsName(motionName)) return true;

            if (anim.IsInTransition(0))
            {
                var next = anim.GetNextAnimatorStateInfo(0);
                if (next.IsName(motionName)) return true;
            }

            return false;
        }

        private static void TryEmitNotification(ActionScene actScene, NPC npc, PendingNotification pending, bool isLesbian)
        {
            try
            {
                var featureLevel = StoreApi.GetItemAmountBought(MoreShopItemsPlugin.DetectorItemId);
                if (featureLevel <= 0) return;

                var mapNo = npc.mapNo;
                if (!actScene.Map.infoDic.TryGetValue(mapNo, out var param)) return;

                var key = new NotificationKey
                {
                    Result = pending.Result,
                    WaitPoint = pending.WpData.wp,
                    ParamIndex = pending.WpData.paramIndex,
                    MotionIndex = pending.WpData.motionIndex,
                    ActionNo = pending.ActionNo,
                    IsLesbian = isLesbian
                };

                var id = npc.GetInstanceID();
                if (_lastNotified.TryGetValue(id, out var prev) && prev.Matches(key))
                    return;

                var locationName = param.DisplayName;
                if (TranslationHelper.TryTranslate(locationName, out var tlLoc))
                    locationName = tlLoc;

                if (featureLevel > 1)
                {
                    var charaName = npc.charaData?.Name?.Trim();
                    if (string.IsNullOrEmpty(charaName)) return;
                    if (TranslationHelper.TryTranslate(charaName, out var tlNam))
                        charaName = tlNam;

                    InformationUI.SetAsync(
                        string.Format(isLesbian ? _infoTextPrefixLesb : _infoTextPrefixMast, charaName, locationName),
                        InformationUI.Mode.Normal).Forget();
                }
                else
                {
                    InformationUI.SetAsync(
                        string.Format(_infoTextPrefixGeneral, locationName),
                        InformationUI.Mode.Normal).Forget();
                }

                _lastNotified[id] = key;
                DebugLog($"Notified {(isLesbian ? "lesbian" : "masturbation")}: {FormatNpcTag(npc)} loc={locationName} active={npc.isActive} wp={pending.WpData.wp?.ID}");
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogException(e);
            }
        }

        private static void SetBlockReason(RecoveryCandidate cand, string reason)
        {
            if (cand.LastBlockReason == reason) return;
            cand.LastBlockReason = reason;
            DebugLog($"Waiting recovery({cand.Source}) {FormatNpcTag(cand.Npc)} gen={cand.MapGeneration}: {reason} (timer={cand.Npc?.AI?.actionTimer:F1}/{cand.Npc?.AI?.result?.actionTime:F1})");
        }

        private static void ProcessRecoveryCandidates(ActionScene actScene)
        {
            if (!CanUseDefenseSpeakGetter())
            {
                _recoveryCandidates.Clear();
                return;
            }

            if (actScene.isEventNow)
            {
                DebugLog($"Clear {_recoveryCandidates.Count} recovery candidate(s): isEventNow");
                _recoveryCandidates.Clear();
                return;
            }

            if (actScene.Cycle != null && actScene.Cycle.isActionEnd)
            {
                DebugLog($"Clear {_recoveryCandidates.Count} recovery candidate(s): cycleActionEnd");
                _recoveryCandidates.Clear();
                return;
            }

            var isLoadingFade = Manager.Scene.IsNowLoadingFade;
            var isBusy = isLoadingFade
                || Manager.Game.IsRegulate(true)
                || Program.isADVProcessing
                || (Singleton<Character>.IsInstance() && Character.loading.isLoading);

            var windowSeconds = _recoveryWindowSeconds != null ? _recoveryWindowSeconds.Value : 0;

            var keys = new List<int>(_recoveryCandidates.Keys);
            for (var i = 0; i < keys.Count; i++)
            {
                var id = keys[i];
                if (!_recoveryCandidates.TryGetValue(id, out var cand)) continue;

                var npc = cand.Npc;
                if (!IsRecoverySourceEnabled(cand.Source))
                {
                    _recoveryCandidates.Remove(id);
                    DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)}: configDisabled");
                    continue;
                }

                if (cand.Source == RecoverySource.MapEntry && _hadRealEventThisMap)
                {
                    _recoveryCandidates.Remove(id);
                    DebugLog($"Drop recovery(MapEntry) {FormatNpcTag(npc)}: realEventThisMap");
                    continue;
                }

                if (Time.frameCount <= cand.RegisteredFrame)
                    continue;

                if (!CheckCandidateIdentity(actScene, cand, npc, out var dropReason))
                {
                    _recoveryCandidates.Remove(id);
                    DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)} gen={cand.MapGeneration}: {dropReason} (lastBlock={cand.LastBlockReason ?? "none"})");
                    continue;
                }

                if (actScene.Player == null || actScene.Map == null || isBusy)
                {
                    SetBlockReason(cand, isLoadingFade ? "loadingFade" : "busyOrRegulate");
                    continue;
                }

                if (!npc.isActive || npc.chaCtrl == null || npc.chaCtrl.animBody == null || npc.animator == null || !npc.animator.isActiveAndEnabled)
                {
                    SetBlockReason(cand, "inactiveOrNoAnimator");
                    continue;
                }

                if (npc.mapNo != actScene.Map.no || actScene.Player.mapNo != npc.mapNo)
                {
                    _recoveryCandidates.Remove(id);
                    DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)} gen={cand.MapGeneration}: mapMismatch(npc={npc.mapNo},map={actScene.Map.no},player={actScene.Player.mapNo})");
                    continue;
                }

                if (cand.TimerAtFadeFinished < 0f)
                    cand.TimerAtFadeFinished = npc.AI.actionTimer;

                if (cand.Stage == RecoveryStage.Waiting && windowSeconds > 0
                    && (npc.AI.actionTimer - cand.TimerAtFadeFinished) > windowSeconds)
                {
                    _recoveryCandidates.Remove(id);
                    DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)} gen={cand.MapGeneration}: windowTimeout({windowSeconds}s, lastBlock={cand.LastBlockReason ?? "none"})");
                    continue;
                }

                if (!npc.AI.isRunning || npc.AI.isPaused)
                {
                    SetBlockReason(cand, "aiPausedOrStopped");
                    continue;
                }

                if (cand.Stage == RecoveryStage.Monitoring)
                {
                    CheckContinuedPlayback(actScene, id, cand, npc);
                    continue;
                }

                if (npc.isOtherPeople)
                {
                    cand.SampleTimer = -1f;
                    SetBlockReason(cand, $"otherPeople=[{FormatOtherPeople(npc)}]");
                    continue;
                }

                if (npc.Head == null)
                {
                    SetBlockReason(cand, "headNull");
                    continue;
                }

                if (npc.isSightInPlayer && !CanMasturbateInSight(npc))
                {
                    SetBlockReason(cand, $"sightBlocked(exp={npc.heroine?.HExperience},lewd={npc.heroine?.lewdness})");
                    continue;
                }

                if (HasActiveOtherPauseConflict(actScene, npc))
                {
                    SetBlockReason(cand, $"otherPauseConflict({_activeOtherPauseOwner?.name})");
                    continue;
                }

                if (cand.Stage == RecoveryStage.Confirming)
                {
                    HandleConfirmingCandidate(actScene, id, cand, npc);
                    continue;
                }
                if (Time.unscaledTime < cand.NextAttemptUnscaledTime || npc.animator.IsInTransition(0))
                    continue;

                if (npc.isOnanism && !npc.animator.GetCurrentAnimatorStateInfo(0).IsName(cand.ElseMotion))
                {
                    BeginPlaybackCheck(cand, npc);
                    continue;
                }
                AttemptRecovery(actScene, id, cand, npc);
            }
        }

        private static bool CheckCandidateIdentity(ActionScene actScene, RecoveryCandidate cand, NPC npc, out string reason)
        {
            reason = null;
            if (npc == null)
            {
                reason = "npcDestroyed";
                return false;
            }
            if (cand.MapGeneration != _mapGeneration)
            {
                reason = $"mapGenChanged({cand.MapGeneration}!={_mapGeneration})";
                return false;
            }
            var ai = npc.AI;
            if (ai == null || ai.result == null || !ai.isArrival || ai.target != null)
            {
                reason = $"aiChanged(arr={ai?.isArrival},targetNull={ai?.target == null},resultNull={ai?.result == null})";
                return false;
            }
            if (ai.actionNo != cand.ActionNo || !IsMasturbationAction(ai.actionNo))
            {
                reason = $"actionNoChanged({ai.actionNo}!={cand.ActionNo})";
                return false;
            }
            if (!ReferenceEquals(ai.result, cand.Result))
            {
                reason = "resultChanged";
                return false;
            }
            if (!(ai.actionTimer < ai.result.actionTime))
            {
                reason = $"actionTimerEnded({ai.actionTimer:F1}/{ai.result.actionTime:F1})";
                return false;
            }

            if (npc.motion == null)
            {
                reason = "motionNull";
                return false;
            }

            var wpData = npc.wpData;
            if (wpData == null || wpData.wp != cand.WaitPoint || wpData.paramIndex != cand.ParamIndex || wpData.motionIndex != cand.MotionIndex)
            {
                reason = "wpDataChanged";
                return false;
            }
            if (wpData.wp == null || wpData.wp.chara != npc)
            {
                reason = "lostWpOwnership";
                return false;
            }
            cand.WpData = wpData;

            if (npc.isTalking || (npc.speak != null && npc.speak.isOpen))
            {
                reason = "talkingOrSpeakOpen";
                return false;
            }
            if (IsDefenseSpeak(npc) || npc.isOnanismInSight)
            {
                reason = $"defOrInSight(def={IsDefenseSpeak(npc)},inSight={npc.isOnanismInSight})";
                return false;
            }

            if (npc.motion.state != cand.MainMotion && npc.motion.state != cand.ElseMotion)
            {
                reason = $"motionStateChanged({npc.motion.state})";
                return false;
            }

            return true;
        }

        private static bool CanMasturbateInSight(NPC npc)
        {
            var heroine = npc.heroine;
            return heroine != null
                && heroine.HExperience > Heroine.HExperienceKind.不慣れ
                && heroine.lewdness >= 80;
        }

        private static void AttemptRecovery(ActionScene actScene, int id, RecoveryCandidate cand, NPC npc)
        {
            if (!_recoveringNpcIds.Add(id)) return;

            cand.Attempts++;
            var player = actScene.Player;
            var prevFlag = player.isOnanismMotionPlay;
            var threw = false;
            try
            {
                player.isOnanismMotionPlay = true;
                npc.PlayAnimation();
            }
            catch (Exception e)
            {
                threw = true;
                UnityEngine.Debug.LogException(e);
            }
            finally
            {
                player.isOnanismMotionPlay = prevFlag;
                _recoveringNpcIds.Remove(id);
            }

            if (threw)
            {
                _recoveryCandidates.Remove(id);
                DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)}: PlayAnimation threw");
                return;
            }

            if (npc != null && npc.isActive && npc.isOnanism)
            {
                BeginPlaybackCheck(cand, npc);
                DebugLog($"Recovery invoked({cand.Source}) {FormatNpcTag(npc)} attempt={cand.Attempts}, confirming animator state={cand.MainMotion}");
            }
            else if (cand.Attempts >= MaxRecoveryAttempts)
            {
                _recoveryCandidates.Remove(id);
                DebugLog($"Drop recovery({cand.Source}) {FormatNpcTag(npc)}: failed after {cand.Attempts} attempts (state={npc?.motion?.state})");
            }
            else
            {
                cand.NextAttemptUnscaledTime = Time.unscaledTime + RecoveryRetryBackoffSeconds;
                SetBlockReason(cand, $"retryAfterState={npc?.motion?.state}");
            }
        }

        private static void BeginPlaybackCheck(RecoveryCandidate cand, NPC npc)
        {
            cand.Stage = RecoveryStage.Confirming;
            cand.AttemptTimer = npc.AI.actionTimer;
            cand.SampleTimer = -1f;
        }

        private static void HandleConfirmingCandidate(ActionScene actScene, int id, RecoveryCandidate cand, NPC npc)
        {
            var anim = npc.animator;
            var current = anim.GetCurrentAnimatorStateInfo(0);
            var timer = npc.AI.actionTimer;
            if (!npc.isOnanism || anim.IsInTransition(0) || !current.IsName(cand.MainMotion))
            {
                cand.SampleTimer = -1f;
            }
            else if (cand.SampleTimer < 0f)
            {
                cand.SampleTimer = timer;
                cand.SampleNormalizedTime = current.normalizedTime;
            }
            else if (timer - cand.SampleTimer >= StablePlaybackSeconds
                && Mathf.Abs(current.normalizedTime - cand.SampleNormalizedTime) > 0.0001f)
            {
                cand.Stage = RecoveryStage.Monitoring;
                cand.SampleTimer = -1f;
                if (_activeOtherPauseOwner != npc)
                {
                    actScene.OtherAIPause(npc, true);
                    cand.PausedOthers = true;
                }
                if (npc.isPlayerAction && actScene.actionChangeUI != null)
                    actScene.actionChangeUI.Set(ActionChangeUI.ActionType.Onanism);

                if (_notifyMast != null && _notifyMast.Value)
                    EnqueueNotification(npc, npc.wpData, false);
                DebugLog($"Recovery CONFIRMED({cand.Source}) {FormatNpcTag(npc)} gen={cand.MapGeneration} motion={cand.MainMotion} progress={cand.SampleNormalizedTime:F3}->{current.normalizedTime:F3} attempts={cand.Attempts} pauseOwner={_activeOtherPauseOwner == npc}");
                return;
            }

            if (timer - cand.AttemptTimer >= AnimatorStartTimeoutSeconds)
                RetryFallbackOrStop(actScene, id, cand, npc, "startTimeout");
        }

        private static void CheckContinuedPlayback(ActionScene scene, int id, RecoveryCandidate cand, NPC npc)
        {
            var anim = npc.animator;
            if (npc.isOnanism && (anim.IsInTransition(0) || anim.GetCurrentAnimatorStateInfo(0).IsName(cand.MainMotion)))
            {
                cand.SampleTimer = -1f;
                return;
            }
            if (cand.SampleTimer < 0f)
                cand.SampleTimer = npc.AI.actionTimer;
            else if (npc.AI.actionTimer - cand.SampleTimer >= StablePlaybackSeconds)
                RetryFallbackOrStop(scene, id, cand, npc, "playbackLost");
        }

        private static void RetryFallbackOrStop(ActionScene scene, int id, RecoveryCandidate cand, NPC npc, string reason)
        {
            var anim = npc.animator;
            var current = anim.GetCurrentAnimatorStateInfo(0);
            var fallback = !anim.IsInTransition(0) && current.IsName(cand.ElseMotion);
            DebugLog($"Recovery {reason} {FormatNpcTag(npc)} logical={npc.motion.state} animator={current.shortNameHash} fallback={fallback} transition={anim.IsInTransition(0)} progress={current.normalizedTime:F3} timer={npc.AI.actionTimer:F1}/{cand.Result.actionTime:F1} others=[{FormatOtherPeople(npc)}]");
            if (cand.PausedOthers && _activeOtherPauseOwner == npc && scene.otherPauseNPC == npc)
            {
                scene.OtherAIPause(null, false);
                cand.PausedOthers = false;
            }
            if (!fallback || cand.Attempts >= MaxRecoveryAttempts)
            {
                _recoveryCandidates.Remove(id);
                return;
            }
            cand.Stage = RecoveryStage.Waiting;
            cand.SampleTimer = -1f;
            cand.NextAttemptUnscaledTime = Time.unscaledTime + RecoveryRetryBackoffSeconds;
            SetBlockReason(cand, reason + "_retry");
        }

        private static void SetLesbianBlockReason(LesbianRecoveryCandidate cand, string reason)
        {
            if (cand.LastBlockReason == reason) return;
            cand.LastBlockReason = reason;
            DebugLog($"Waiting lesbian recovery({cand.Source}) main={FormatNpcTag(cand.MainNpc)} sub={FormatNpcTag(cand.SubNpc)} gen={cand.MapGeneration}: {reason}");
        }

        private static bool CheckLesbianCandidateIdentity(
            LesbianRecoveryCandidate cand,
            NPC mainNpc,
            NPC subNpc,
            bool requireSharedWpData,
            out string reason)
        {
            reason = null;
            if (mainNpc == null || subNpc == null)
            {
                reason = "npcDestroyed";
                return false;
            }
            if (cand.MapGeneration != _mapGeneration)
            {
                reason = $"mapGenChanged({cand.MapGeneration}!={_mapGeneration})";
                return false;
            }

            var mainAi = mainNpc.AI;
            var subAi = subNpc.AI;
            if (mainAi == null || subAi == null)
            {
                reason = "aiNull";
                return false;
            }
            if (mainAi.actionNo != cand.MainActionNo || (mainAi.actionNo != 26 && mainAi.actionNo != 53) || subAi.actionNo != 27)
            {
                reason = $"actionNoChanged(main={mainAi.actionNo},sub={subAi.actionNo})";
                return false;
            }
            if (!ReferenceEquals(mainAi.result, cand.MainResult) || !ReferenceEquals(subAi.result, cand.SubResult))
            {
                reason = "resultChanged";
                return false;
            }
            if (mainAi.result == null || subAi.result == null)
            {
                reason = "resultNull";
                return false;
            }
            if (!(mainAi.actionTimer < mainAi.result.actionTime))
            {
                reason = $"mainTimerEnded({mainAi.actionTimer:F1}/{mainAi.result.actionTime:F1})";
                return false;
            }
            if (!(subAi.actionTimer < subAi.result.actionTime))
            {
                reason = $"subTimerEnded({subAi.actionTimer:F1}/{subAi.result.actionTime:F1})";
                return false;
            }
            if (!mainNpc.isArrival || !mainAi.isArrival || !subAi.isArrival)
            {
                reason = $"arrivalChanged(mBase={mainNpc.isArrival},mAi={mainAi.isArrival},sBase={subNpc.isArrival},sAi={subAi.isArrival})";
                return false;
            }
            if (mainAi.target != null || subAi.target != mainNpc)
            {
                reason = $"targetChanged(mTargetNull={mainAi.target == null},sTargetMatch={subAi.target == mainNpc})";
                return false;
            }
            if (mainAi.TargetReceiver(p => p.actionNo == 27 && p.isArrival) != subNpc)
            {
                reason = "receiverMismatch";
                return false;
            }

            var mainWp = mainNpc.wpData;
            if (mainWp == null || mainWp.wp == null || mainWp.wp != cand.WaitPoint
                || mainWp.paramIndex != cand.ParamIndex || mainWp.motionIndex != cand.MotionIndex
                || mainWp.wp.chara != mainNpc)
            {
                reason = "mainWpChanged";
                return false;
            }
            if (mainWp.motion == null || mainWp.motion.motion != cand.BaseMotion)
            {
                reason = "baseMotionChanged";
                return false;
            }
            if (requireSharedWpData ? !ReferenceEquals(subNpc.wpData, mainWp) : subNpc.wpData != null)
            {
                reason = requireSharedWpData ? "sharedWpMismatch" : "subAlreadyHasPoint";
                return false;
            }

            if (mainNpc.motion == null || subNpc.motion == null)
            {
                reason = "motionNull";
                return false;
            }
            if ((mainNpc.isTalking && mainNpc.motion.state != NPC.ListenState)
                || (subNpc.isTalking && subNpc.motion.state != NPC.TalkState)
                || (mainNpc.speak != null && mainNpc.speak.isOpen)
                || (subNpc.speak != null && subNpc.speak.isOpen))
            {
                reason = $"unexpectedTalkOrSpeakOpen({mainNpc.motion.state}/{subNpc.motion.state})";
                return false;
            }
            if (IsDefenseSpeak(mainNpc) || IsDefenseSpeak(subNpc))
            {
                reason = "defenseSpeak";
                return false;
            }

            return true;
        }

        private static bool AreLesbianPairEnvironmentReady(
            ActionScene actScene,
            NPC mainNpc,
            NPC subNpc,
            out string blockReason)
        {
            blockReason = null;
            if (actScene == null || actScene.Player == null || actScene.Map == null)
            {
                blockReason = "sceneNotReady";
                return false;
            }
            if (!mainNpc.isActive || !subNpc.isActive)
            {
                blockReason = "inactive";
                return false;
            }
            if (!mainNpc.AI.isRunning || mainNpc.AI.isPaused || !subNpc.AI.isRunning || subNpc.AI.isPaused)
            {
                blockReason = $"aiPausedOrStopped(m={mainNpc.AI.isRunning}/{mainNpc.AI.isPaused},s={subNpc.AI.isRunning}/{subNpc.AI.isPaused})";
                return false;
            }
            if (mainNpc.chaCtrl == null || mainNpc.chaCtrl.animBody == null
                || mainNpc.animator == null || !mainNpc.animator.isActiveAndEnabled
                || subNpc.chaCtrl == null || subNpc.chaCtrl.animBody == null
                || subNpc.animator == null || !subNpc.animator.isActiveAndEnabled)
            {
                blockReason = "noAnimator";
                return false;
            }

            var mainOthers = mainNpc.otherPeopleList;
            var subOthers = subNpc.otherPeopleList;
            if (mainOthers == null || subOthers == null
                || mainOthers.Count != 1 || subOthers.Count != 1
                || mainOthers[0] != subNpc || subOthers[0] != mainNpc)
            {
                blockReason = $"thirdPersonPresent([{FormatOtherPeople(mainNpc)}])";
                return false;
            }

            if (mainNpc.Head == null || subNpc.Head == null)
            {
                blockReason = "headNull";
                return false;
            }

            if (mainNpc.isSightInPlayer || subNpc.isSightInPlayer)
            {
                blockReason = $"sightBlocked(main={mainNpc.isSightInPlayer},sub={subNpc.isSightInPlayer})";
                return false;
            }

            return true;
        }

        private static void HandleConfirmingLesbianCandidate(
            ActionScene actScene,
            int mainId,
            LesbianRecoveryCandidate cand,
            NPC mainNpc,
            NPC subNpc,
            bool isBusy)
        {
            if (isBusy || actScene.Player == null || actScene.Map == null)
            {
                SetLesbianBlockReason(cand, "confirmBusyOrLoading");
                return;
            }

            if (!CheckLesbianCandidateIdentity(cand, mainNpc, subNpc, true, out var dropReason))
            {
                _lesbianRecoveryCandidates.Remove(mainId);
                DebugLog($"Drop lesbian recovery confirm main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: {dropReason}");
                return;
            }

            if (mainNpc.mapNo != actScene.Map.no || subNpc.mapNo != actScene.Map.no || actScene.Player.mapNo != actScene.Map.no)
            {
                _lesbianRecoveryCandidates.Remove(mainId);
                DebugLog($"Drop lesbian recovery confirm main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: mapMismatch");
                return;
            }

            var expectedSubMotion = cand.BaseMotion + "_sub";
            var logicOk = subNpc.isLesbian
                && mainNpc.motion.state == cand.BaseMotion
                && subNpc.motion.state == expectedSubMotion;
            var animOk = logicOk
                && IsAnimatorPlayingMotion(mainNpc, cand.BaseMotion)
                && IsAnimatorPlayingMotion(subNpc, expectedSubMotion);

            if (animOk)
            {
                _lesbianRecoveryCandidates.Remove(mainId);

                if (AreLesbianPairEnvironmentReady(actScene, mainNpc, subNpc, out var envBlock)
                    && !actScene.isEventNow
                    && !HasActiveOtherPauseConflict(actScene, subNpc))
                {
                    if (_activeOtherPauseOwner != subNpc)
                        actScene.OtherAIPause(subNpc, true);
                }
                else
                {
                    DebugLog($"Lesbian recovery skip OtherAIPause main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: event={actScene.isEventNow} env={envBlock ?? "ok"} pauseOwner={_activeOtherPauseOwner?.name}");
                    return;
                }

                if (_notifyLesb != null && _notifyLesb.Value && subNpc.wpData != null)
                    EnqueueNotification(subNpc, subNpc.wpData, true);
                DebugLog($"Lesbian recovery CONFIRMED({cand.Source}) main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)} motion={cand.BaseMotion}");
                return;
            }

            if (cand.ConfirmFramesRemaining > 0)
            {
                cand.ConfirmFramesRemaining--;
                return;
            }

            _lesbianRecoveryCandidates.Remove(mainId);
            DebugLog($"Drop lesbian recovery main={FormatNpcTag(mainNpc)}({mainNpc.motion?.state}) sub={FormatNpcTag(subNpc)}({subNpc.motion?.state}): animator failed to enter {cand.BaseMotion}/{expectedSubMotion}");
        }

        private static void ProcessLesbianRecoveryCandidates(ActionScene actScene)
        {
            if (actScene.isEventNow || (actScene.Cycle != null && actScene.Cycle.isActionEnd))
            {
                _lesbianRecoveryCandidates.Clear();
                return;
            }

            var isLoadingFade = Manager.Scene.IsNowLoadingFade;
            var isBusy = isLoadingFade
                || Manager.Game.IsRegulate(true)
                || Program.isADVProcessing
                || (Singleton<Character>.IsInstance() && Character.loading.isLoading);

            var windowSeconds = _recoveryWindowSeconds != null ? _recoveryWindowSeconds.Value : 0;

            var keys = new List<int>(_lesbianRecoveryCandidates.Keys);
            for (var i = 0; i < keys.Count; i++)
            {
                var mainId = keys[i];
                if (!_lesbianRecoveryCandidates.TryGetValue(mainId, out var cand)) continue;
                if (!IsLesbianRecoveryEnabled(cand.Source) || (cand.Source == RecoverySource.MapEntry && _hadRealEventThisMap))
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    continue;
                }
                if (Time.frameCount <= cand.RegisteredFrame) continue;

                var mainNpc = cand.MainNpc;
                var subNpc = cand.SubNpc;
                if (cand.Stage == RecoveryStage.Confirming)
                {
                    HandleConfirmingLesbianCandidate(actScene, mainId, cand, mainNpc, subNpc, isBusy);
                    continue;
                }

                if (!CheckLesbianCandidateIdentity(cand, mainNpc, subNpc, false, out var dropReason))
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Drop lesbian recovery main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: {dropReason}");
                    continue;
                }

                if (mainNpc.motion.state == cand.BaseMotion)
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    continue;
                }

                if (actScene.Player == null || actScene.Map == null || isBusy)
                {
                    SetLesbianBlockReason(cand, isLoadingFade ? "loadingFade" : "busyOrLoading");
                    continue;
                }

                if (mainNpc.mapNo != actScene.Map.no || subNpc.mapNo != actScene.Map.no || actScene.Player.mapNo != actScene.Map.no)
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Drop lesbian recovery main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: mapMismatch");
                    continue;
                }

                if (cand.TimerAtFadeFinished < 0f)
                    cand.TimerAtFadeFinished = mainNpc.AI.actionTimer;

                if (windowSeconds > 0 && (mainNpc.AI.actionTimer - cand.TimerAtFadeFinished) > windowSeconds)
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Drop lesbian recovery main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: windowTimeout({windowSeconds}s, lastBlock={cand.LastBlockReason ?? "none"})");
                    continue;
                }

                if (!AreLesbianPairEnvironmentReady(actScene, mainNpc, subNpc, out var blockReason))
                {
                    SetLesbianBlockReason(cand, blockReason);
                    continue;
                }

                if (HasActiveOtherPauseConflict(actScene, mainNpc) && _activeOtherPauseOwner != subNpc)
                {
                    SetLesbianBlockReason(cand, $"otherPauseConflict({_activeOtherPauseOwner?.name})");
                    continue;
                }

                var subId = subNpc.GetInstanceID();
                if (!_recoveringNpcIds.Add(mainId)) continue;
                var addedSub = _recoveringNpcIds.Add(subId);
                if (!addedSub)
                {
                    _recoveringNpcIds.Remove(mainId);
                    continue;
                }

                var player = actScene.Player;
                var prevFlag = player.isLesMotionPlay;
                var threw = false;
                var subPlayed = false;
                string subAbortReason = null;
                var expectedSubMotion = cand.BaseMotion + "_sub";
                try
                {
                    player.isLesMotionPlay = true;
                    subNpc.PlayAnimation();

                    if (actScene.isEventNow || (actScene.Cycle != null && actScene.Cycle.isActionEnd))
                    {
                        subAbortReason = "eventOrCycleEndAfterSubPlay";
                    }
                    else if (!CheckLesbianCandidateIdentity(cand, mainNpc, subNpc, true, out var postSubDrop))
                    {
                        subAbortReason = $"identityAfterSubPlay({postSubDrop})";
                    }
                    else if (actScene.Map == null || actScene.Player == null || actScene.Player != player
                        || mainNpc.mapNo != actScene.Map.no || subNpc.mapNo != actScene.Map.no || player.mapNo != actScene.Map.no)
                    {
                        subAbortReason = "mapMismatchAfterSubPlay";
                    }
                    else if (!subNpc.isLesbian || subNpc.motion.state != expectedSubMotion)
                    {
                        subAbortReason = $"subStateMismatch({subNpc.motion?.state})";
                    }
                    else if (!AreLesbianPairEnvironmentReady(actScene, mainNpc, subNpc, out var postSubEnv))
                    {
                        subAbortReason = $"envAfterSubPlay({postSubEnv})";
                    }
                    else if (HasActiveOtherPauseConflict(actScene, mainNpc) && _activeOtherPauseOwner != subNpc)
                    {
                        subAbortReason = $"pauseConflictAfterSubPlay({_activeOtherPauseOwner?.name})";
                    }
                    else
                    {
                        subPlayed = true;
                        mainNpc.PlayAnimation();
                    }
                }
                catch (Exception e)
                {
                    threw = true;
                    UnityEngine.Debug.LogException(e);
                }
                finally
                {
                    player.isLesMotionPlay = prevFlag;
                    _recoveringNpcIds.Remove(mainId);
                    _recoveringNpcIds.Remove(subId);
                }

                if (threw)
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Drop lesbian recovery main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: PlayAnimation threw");
                }
                else if (!subPlayed)
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Lesbian recovery aborted before main PlayAnimation main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}: {subAbortReason}");
                }
                else if (subNpc != null && mainNpc != null
                    && ReferenceEquals(subNpc.wpData, mainNpc.wpData)
                    && subNpc.isLesbian
                    && mainNpc.motion != null && mainNpc.motion.state == cand.BaseMotion
                    && subNpc.motion != null && subNpc.motion.state == expectedSubMotion)
                {
                    cand.Stage = RecoveryStage.Confirming;
                    cand.ConfirmFramesRemaining = ActiveAnimatorConfirmFrames;
                    DebugLog($"Lesbian recovery invoked({cand.Source}) main={FormatNpcTag(mainNpc)} sub={FormatNpcTag(subNpc)}, confirming animator states={cand.BaseMotion}/{expectedSubMotion}");
                }
                else
                {
                    _lesbianRecoveryCandidates.Remove(mainId);
                    DebugLog($"Lesbian recovery incomplete main={FormatNpcTag(mainNpc)}({mainNpc?.motion?.state}) sub={FormatNpcTag(subNpc)}({subNpc?.motion?.state})");
                }
            }
        }
    }
}
