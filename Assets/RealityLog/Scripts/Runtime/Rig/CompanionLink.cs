# nullable enable

using System;
using System.Collections.Concurrent;
using UnityEngine;
using RealityLog.Common;

namespace RealityLog.Rig
{
    /// <summary>
    /// The headset's side of the phone companion: packages/sx-companion-android's
    /// CompanionHeadset (the GATT central, handshake, keys, framing and the Keystore pairing
    /// store, in Assets/Plugins/Android/sx-companion-release.aar), driven through JNI. The
    /// protocol is the library's alone; this class passes what the headset knows in, and queues
    /// the library's callbacks (they arrive on its own thread) for <see cref="Drain"/> on the
    /// main thread. Null where the library is absent (the editor): the Pod card then shows no
    /// Phone section.
    /// </summary>
    public sealed class CompanionLink : IDisposable
    {
        public const string HeadsetClassName = "io.sentientx.sx.companion.CompanionHeadset";
        public const string ListenerInterfaceName = "io.sentientx.sx.companion.CompanionHeadset$Listener";
        public const string StatusBuilderClassName = "io.sentientx.sx.companion.HeadsetStatusBuilder";

        /// <summary>
        /// The answer to a phone that still asks to end the collection (companion.proto keeps
        /// END_COLLECTION, and the library's Listener still declares it): the headset has no such
        /// control, because the Factory ends a collection between episodes when a change needs it.
        /// </summary>
        public const string EndCollectionRefusal = "The Factory ends collections itself; keep recording";

        private readonly AndroidJavaObject headset;
        private readonly ConcurrentQueue<(string kind, string a, string b, int code)> events;

        /// <summary>The paired phone, read from the store at open and after each change (the store is Keystore-wrapped).</summary>
        public bool Paired { get; private set; }
        public string PhoneName { get; private set; } = "";
        public string OperatorName { get; private set; } = "";
        /// <summary>
        /// The paired phone's person, their central principal id (CompanionAccept.collector_id,
        /// the library's pairedCollectorId); "" when the phone did not say one (an older phone)
        /// or the library predates it. What the rig's heartbeat names (sx_rig_phone_link).
        /// </summary>
        public string CollectorId { get; private set; } = "";

        private CompanionLink(AndroidJavaObject headset, ConcurrentQueue<(string, string, string, int)> events)
        {
            this.headset = headset;
            this.events = events;
            RefreshPairing();
        }

        /// <summary>The library on this activity, or null (with the reason logged) when it cannot load.</summary>
        public static CompanionLink? Open()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                var events = new ConcurrentQueue<(string, string, string, int)>();
                using var player = new AndroidJavaClass(Constants.UNITY_PLAYER_CLASS_NAME);
                using var activity = player.GetStatic<AndroidJavaObject>(Constants.UNITY_PLAYER_CURRENT_ACTIVITY_VARIABLE_NAME);
                return new CompanionLink(new AndroidJavaObject(HeadsetClassName, activity, new Listener(events)), events);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] CompanionLink: the companion library did not load: {ex.Message}");
                return null;
            }
#else
            return null;
#endif
        }

        /// <summary>
        /// Applies the library's queued callbacks (main thread): its states and errors to
        /// <paramref name="tracker"/>, the phone's control asks to <paramref name="controlAsk"/>. A phone that no longer
        /// holds this pairing is forgotten here too.
        /// </summary>
        public void Drain(CompanionLinkTracker tracker, Action<PodControl> controlAsk)
        {
            while (events.TryDequeue(out var e))
            {
                switch (e.kind)
                {
                    case "state":
                        if (e.a is "connected" or "idle") RefreshPairing();
                        tracker.OnState(e.a, Paired);
                        break;
                    case "paired":
                        RefreshPairing();
                        break;
                    case "error":
                        Debug.LogWarning($"[{Constants.LOG_TAG}] CompanionLink: {(e.code > 0 ? $"E{e.code} " : "")}{e.a}: {e.b}");
                        if (tracker.OnError(e.a, e.b))
                        {
                            headset.Call("forget");
                            RefreshPairing();
                        }
                        break;
                    case "control":
                        controlAsk((PodControl)Enum.Parse(typeof(PodControl), e.a));
                        break;
                    case "offline_scan":
                        var proof = e.a;
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try { SxRig.OfflineScan(proof); }
                            catch (Exception ex) { Debug.LogWarning($"[{Constants.LOG_TAG}] Signed table scan refused: {ex.Message}"); }
                        });
                        break;
                    case "end_collection":
                        Debug.Log($"[{Constants.LOG_TAG}] CompanionLink: the phone asked End collection; refused, the Factory ends collections");
                        headset.Call<bool>("sendCommandResult", "END_COLLECTION", false, EndCollectionRefusal);
                        break;
                }
            }
        }

        /// <summary>
        /// Starts pairing with the phone that shows <paramref name="qr"/> (sxc1:...); the Hello
        /// names the pod (empty before enrolment) and this headset's serial. False when the
        /// library refused the code (its reason arrives as an error).
        /// </summary>
        public bool Pair(string qr, string podId, string podName, string headsetId) =>
            headset.Call<bool>("pair", qr, podId, podName, headsetId);

        /// <summary>Keeps a session with the paired phone up, reconnecting when it drops.</summary>
        public void Connect() => headset.Call("connect");

        /// <summary>Stops looking for and talking to the phone; the pairing stays.</summary>
        public void Disconnect() => headset.Call("disconnect");

        /// <summary>Disconnects and deletes the pairing secret.</summary>
        public void Forget()
        {
            headset.Call("forget");
            Paired = false;
            PhoneName = "";
            OperatorName = "";
            CollectorId = "";
        }

        /// <summary>How one of the operator's controls ended, pressed on the phone or on the Pod card. False when no session is open.</summary>
        public bool SendCommandResult(PodControlResult result) =>
            headset.Call<bool>("sendCommandResult", PodControlWords.WireName(result.Control), result.Ok, result.Message);

        /// <summary>
        /// Sends one HeadsetStatus, written by <see cref="HeadsetStatusMap"/>; the library repeats
        /// the latest every 5 s and sends it again when a session opens. False when none is open.
        /// </summary>
        public bool SendStatus(Action<IHeadsetStatusWriter> write)
        {
            using var builder = new AndroidJavaObject(StatusBuilderClassName);
            write(new BuilderWriter(builder));
            return headset.Call<bool>("sendStatus", builder);
        }

        public void Dispose()
        {
            try
            {
                headset.Call("close");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] CompanionLink: close: {ex.Message}");
            }
            headset.Dispose();
        }

        private void RefreshPairing()
        {
            Paired = headset.Call<bool>("isPaired");
            PhoneName = Paired ? headset.Call<string>("pairedPhoneName") ?? "" : "";
            OperatorName = Paired ? headset.Call<string>("pairedOperatorName") ?? "" : "";
            CollectorId = Paired ? PairedCollectorId() : "";
        }

        /// <summary>The library's pairedCollectorId; "" from a library without it, so an older .aar still pairs (unattributed).</summary>
        private string PairedCollectorId()
        {
            try
            {
                return headset.Call<string>("pairedCollectorId") ?? "";
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{Constants.LOG_TAG}] CompanionLink: pairedCollectorId: {ex.Message}");
                return "";
            }
        }

        /// <summary>CompanionHeadset.Listener: each callback is queued for the main thread.</summary>
        private sealed class Listener : AndroidJavaProxy
        {
            private readonly ConcurrentQueue<(string, string, string, int)> events;

            public Listener(ConcurrentQueue<(string, string, string, int)> events) : base(ListenerInterfaceName) => this.events = events;

            // Called through JNI by name and argument types, on the library's thread. An interface
            // method with no matching C# method throws "No such proxy method" in the library and is
            // lost; scripts/check_proxy_listeners.py holds this class to the shipped AAR's Listener.
            public void onState(string state, string detail) => events.Enqueue(("state", state ?? "", detail ?? "", 0));
            public void onPaired(string phoneName, string operatorDisplayName) => events.Enqueue(("paired", phoneName ?? "", operatorDisplayName ?? "", 0));
            public void onOfflineScan(string proof) => events.Enqueue(("offline_scan", proof, "", 0));
            public void onCheckAsk() => events.Enqueue(("control", nameof(PodControl.Check), "", 0));
            public void onStartAsk() => events.Enqueue(("control", nameof(PodControl.Start), "", 0));
            public void onStopAsk() => events.Enqueue(("control", nameof(PodControl.Stop), "", 0));
            // Declared by the library's Listener; answered with a refusal so the phone does not wait.
            public void onEndCollectionAsk() => events.Enqueue(("end_collection", "", "", 0));
            // The Listener since sx #4505 (the AAR builds 130-133 ship): the failure's support code
            // (CompanionFailure.supportCode) third. Builds 130-133 had only the two-argument form, so
            // every headset-side error threw and REJECTED, Bluetooth-off and permission never arrived.
            public void onError(string failure, string detail, int supportCode) => events.Enqueue(("error", failure ?? "", detail ?? "", supportCode));
            // An AAR from before sx #4505.
            public void onError(string failure, string detail) => events.Enqueue(("error", failure ?? "", detail ?? "", 0));
        }

        /// <summary>HeadsetStatus fields into the library's HeadsetStatusBuilder; absent optionals go as -1.</summary>
        private sealed class BuilderWriter : IHeadsetStatusWriter
        {
            private readonly AndroidJavaObject builder;

            public BuilderWriter(AndroidJavaObject builder) => this.builder = builder;

            // Each builder call returns the builder; that extra reference is released at once.
            private void Call(string method, params object[] args) => builder.Call<AndroidJavaObject>(method, args)?.Dispose();

            public void Header(bool recording, int? batteryPct, string podId, string podName, string collector)
            {
                Call("setRecording", recording);
                Call("setBattery", batteryPct ?? -1);
                Call("setPod", podId, podName);
                Call("setCollector", collector);
            }

            public void Blocker(string headline, string action) => Call("setBlocker", headline, action);

            public void Device(string role, string side, string port, PodDeviceState state, string detail, string fix) =>
                Call("addDevice", role, side, port, HeadsetStatusMap.StateName(state), detail, fix);

            public void Collection(string task, long credited, long requested, long awaitingReview, string expects, bool factoryLinkOk, long? heardSecondsAgo) =>
                Call("setCollection", task, Clamp(credited), Clamp(requested), Clamp(awaitingReview), expects, factoryLinkOk,
                    heardSecondsAgo is long ago ? Clamp(ago) : -1);

            public void Episode(string id, int stage, string reason, string fix) =>
                Call("addEpisode", id, HeadsetStatusMap.StageNames[stage], reason, fix);

            public void Controllers(int? leftPct, int? rightPct) => Call("setControllerBattery", leftPct ?? -1, rightPct ?? -1);

            public void LocalStorage(long? sealedTakes, long? minutes) =>
                Call("setLocalStorage", sealedTakes.HasValue ? Clamp(sealedTakes.Value) : -1,
                    minutes.HasValue ? Clamp(minutes.Value) : -1);

            public void EventDelivery(long? queued, long? lastEvent) =>
                Call("setEventDelivery", queued.HasValue ? Clamp(queued.Value) : -1, lastEvent ?? -1L);
            public void ScanChallenge(string challenge, string acceptedNonce) => Call("setOfflineChallenge", challenge, acceptedNonce);
            public void StartBlocked(bool blocked) => Call("setStartBlocked", blocked);

            public void BlockerNotice(OperatorNotice notice, OperatorMessage words) =>
                Call("setBlockerNotice", notice.Code, Owner(words.Who), Args(notice), words.Headline, words.StillFine, words.Action);

            public void Warning(OperatorNotice notice, OperatorMessage words) =>
                Call("addWarning", notice.Code, Owner(words.Who), Args(notice), words.Headline, words.StillFine, words.Action);

            public void EpisodeNotice(OperatorNotice notice, OperatorMessage words) =>
                Call("setEpisodeNotice", notice.Code, Owner(words.Who), Args(notice), words.Headline, words.StillFine, words.Action);

            public void EpisodeSealing(long seconds) => Call("setEpisodeSealingSeconds", Clamp(seconds));

            /// <summary>companion.proto's HeadsetNoticeOwner name without its prefix.</summary>
            private static string Owner(string who) => who switch
            {
                "collector" => "COLLECTOR",
                "floor_manager" => "FLOOR_MANAGER",
                _ => "TECHNICIAN",
            };

            /// <summary>The arguments as name, value pairs in one array (a Java String[]).</summary>
            private static string[] Args(OperatorNotice notice)
            {
                var pairs = new string[notice.Args.Count * 2];
                var i = 0;
                foreach (var arg in notice.Args)
                {
                    pairs[i++] = arg.Key;
                    pairs[i++] = arg.Value;
                }
                return pairs;
            }

            private static int Clamp(long value) => (int)Math.Max(0, Math.Min(value, int.MaxValue));
        }
    }
}
