#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && HOKM_QA_DEVICE_CAPTURE)
using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine.Profiling;
using System.Threading.Tasks;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Add explicitly to the QA-only scene. Retail builds do not contain the
    // overlay. It has no access to credentials, cards, traffic or device IDs.
    public sealed class DeviceQaCapture : MonoBehaviour
    {
        private const string Schema = "hokmnameh-s13-device-capture-v2";
        private static readonly string[] Aliases = { "device-a", "device-b", "device-c", "device-d" };
        private static readonly string[] Checks =
        {
            "Persian labels and layout inspected", "English labels and layout inspected",
            "Foreground resume preserves the same seat", "Reconnect preserves the same seat and turn"
        };

        // A separate S06 sidecar binds to the exact v2 S13 receipt bytes;
        // the v2 capture layout and acceptance verifier remain unchanged.
        private static readonly string[] UiTiers = { "unclassified", "low", "mid", "high" };
        private static readonly string[] UiChecks =
        {
            "Safe area and touch targets reviewed", "Screen reader reviewed",
            "Reduced motion reviewed", "20 navigation returns reviewed"
        };
        [Serializable]
        private sealed class UiObservation
        {
            public int width, height;
            public float safeLeft, safeBottom, safeRight, safeTop, dpi;
            public long allocatedBytes, reservedBytes;
        }
        [Serializable]
        private sealed class UiWindow
        {
            public int targetFps;
            public bool geometryStable;
            public UiObservation start, end;
        }
        [Serializable]
        private sealed class UiProfile
        {
            public string schemaVersion = "hokmnameh-s06-ui-profile-v1";
            public string alias, candidateCommit, apkSha256, captureSha256, unityVersion, tier;
            public int reportedSystemMemoryMiB;
            public UiWindow[] windows;
            public bool[] reviewerChecks;
        }

        [Serializable]
        private sealed class Capture
        {
            public string schemaVersion = Schema;
            public string alias;
            public string candidateCommit;
            public string apkSha256;
            public string measuredAtUtc;
            public string unityVersion;
            public string platform;
            public bool physicalConfirmedByReviewer;
            public bool installedApkHashMatched;
            public QaFrameMeasurement[] windows;
            public float batteryStartPercent;
            public float batteryEndPercent;
            public string batteryStartStatus;
            public string batteryEndStatus;
            public double captureSeconds;
            public int pauseResumeCycles;
            public int reachabilityChanges;
            public bool[] reviewerChecks;
        }

        private readonly QaFrameSampler sampler = new QaFrameSampler();
        private readonly QaBatteryEvidenceFence batteryEvidence=new QaBatteryEvidenceFence();
        private readonly bool[] reviewed = new bool[4];
        private readonly QaFrameMeasurement[] windows = new QaFrameMeasurement[2];
        private readonly UiWindow[] uiWindows = new UiWindow[2];
        private readonly bool[] uiReviewed = new bool[4];
        private int uiTier;
        private string candidateCommit = "";
        private string apkSha256 = "";
        private string verifyingHash = "", verifiedHash = "";
        private Task<bool> artifactCheck;
        private string status = "Enter the evidence identifiers, then start a cohort sample.";
        private int aliasIndex, originalTarget, activeTarget, pauseCycles, reachabilityChanges;
        private bool physical, paused, seenPause, started, show = true, restoreFrameRate;
        private double captureStarted;
        private float batteryStart;
        private string batteryStatusStart;
        private NetworkReachability lastReachability;
        private Vector2 scroll;

        private void Awake()
        {
            if (!Application.isEditor && !Debug.isDebugBuild)
            {
                enabled = false;
                return;
            }
            originalTarget = Application.targetFrameRate;
        }

        private bool ArtifactReady => Application.platform != RuntimePlatform.Android ||
            (verifiedHash.Length == 64 && verifiedHash == apkSha256);

        private bool BatteryEvidenceEligible=>Application.platform!=RuntimePlatform.Android||!started||batteryEvidence.Valid;
        private const string BatteryInvalid="Observed battery state was not discharging/available. Unplug and clear the current sample.";
        private bool ObserveBattery(bool force)
        {
            if(Application.platform!=RuntimePlatform.Android||!started)return true;
            if(!batteryEvidence.Valid)return false;
            double now=Time.realtimeSinceStartupAsDouble;
            // Keep battery polling outside the per-frame hot path except for
            // the inexpensive monotonic cadence test. Force at drill boundaries.
            return !force&&!batteryEvidence.Due(now)||
                batteryEvidence.Observe(now,SystemInfo.batteryStatus==BatteryStatus.Discharging,ReadBattery());
        }
        private void RejectBattery()
        {
            batteryEvidence.Invalidate();
            if(activeTarget!=0)AbortWindow(BatteryInvalid);
            else status=BatteryInvalid;
        }

        private void VerifyArtifact()
        {
            if (Application.platform != RuntimePlatform.Android || artifactCheck != null || activeTarget != 0 ||
                !Application.isFocused || !IsHex(apkSha256,64)) return;
            verifiedHash="";
            verifyingHash=apkSha256;
            var expected=verifyingHash;
            var path=Application.dataPath; // Main-thread platform value; no user-supplied path.
            status="Checking the installed standalone APK; this is not signature verification.";
            artifactCheck=Task.Run(()=>QaInstalledArtifact.Matches(path,expected));
        }

        private void StartWindow(int target)
        {
            if (activeTarget!=0 || paused || !Application.isFocused || !IsHex(candidateCommit, 40) || !IsHex(apkSha256, 64))
            {
                status = "The foreground capture requires the 40-character commit and 64-character artifact hashes.";
                return;
            }
            if (artifactCheck != null || !ArtifactReady)
            {
                status="Verify the installed standalone APK hash before capturing Android measurements.";
                return;
            }
            if (!started)
            {
                double now=Time.realtimeSinceStartupAsDouble;
                float initialBattery=ReadBattery();
                var initialStatus=SystemInfo.batteryStatus;
                if(Application.platform==RuntimePlatform.Android&&
                    !batteryEvidence.Begin(now,initialStatus==BatteryStatus.Discharging,initialBattery))
                {status="Physical Android capture requires an available discharging battery.";return;}
                started = true;
                captureStarted = now;
                batteryStart = initialBattery;
                batteryStatusStart = initialStatus.ToString();
                lastReachability = Application.internetReachability;
            }
            else if(!ObserveBattery(true)){RejectBattery();return;}
            // Collect player frame intervals at both explicit settings; the
            // observed frame time still reflects device and platform limits.
            if (!restoreFrameRate) originalTarget = Application.targetFrameRate;
            restoreFrameRate = true;
            Application.targetFrameRate = target;
            activeTarget = target;
            int index=target == 30 ? 0 : 1;
            windows[index] = null;
            // A reviewer must inspect the current pair rather than silently
            // carry prior checkboxes into a replacement measurement.
            Array.Clear(reviewed,0,reviewed.Length);Array.Clear(uiReviewed,0,uiReviewed.Length);
            physical=false;uiTier=0;
            var observation=ReadUiObservation();
            uiWindows[index]=new UiWindow{targetFps=target,geometryStable=Geometry(observation).Valid,start=observation};
            if (!sampler.Begin(target,Time.realtimeSinceStartupAsDouble))
            { AbortWindow("The frame clock was unavailable."); return; }
            show = false; // Do not render the overlay during a frame sample.
            status = "Measuring frames";
        }

        private void Update()
        {
            if (artifactCheck != null && artifactCheck.IsCompleted)
            {
                bool matched=artifactCheck.Status==TaskStatus.RanToCompletion && artifactCheck.Result && verifyingHash==apkSha256;
                verifiedHash=matched?verifyingHash:"";
                artifactCheck=null;
                status=matched?"Installed APK hash matches. Independent review is still required.":
                    "Installed artifact could not be matched. Use an independently verified standalone QA APK.";
            }
            if (!started) return;
            if(Application.platform==RuntimePlatform.Android&&batteryEvidence.Valid&&!ObserveBattery(false))
            {RejectBattery();return;}
            var reachability = Application.internetReachability;
            if (reachability != lastReachability)
            {
                reachabilityChanges++;
                lastReachability = reachability;
            }
            if (activeTarget == 0) return;
            int index=activeTarget==30?0:1;
            var ui=uiWindows[index];
            if(ui!=null&&!SameUiGeometry(ui.start))ui.geometryStable=false;
            var result=sampler.Tick(Time.realtimeSinceStartupAsDouble,!paused&&Application.isFocused,out var measured);
            if(result==QaFrameSampleStatus.Pending)return;
            if(result==QaFrameSampleStatus.Invalid){AbortWindow("The foreground measurement was interrupted.");return;}
            windows[index]=measured;
            if(ui!=null)
            {
                ui.end=ReadUiObservation();
                ui.geometryStable=ui.geometryStable&&SameUiGeometry(ui.start);
            }
            activeTarget=0;
            RestoreFrameRate();
            show=true;
            status="Window captured. Review lifecycle and network separately.";
        }

        private void AbortWindow(string reason)
        {
            sampler.Cancel();
            if(activeTarget!=0)uiWindows[activeTarget==30?0:1]=null;
            activeTarget=0;
            RestoreFrameRate();
            show=true;
            status=reason;
        }

        private void OnApplicationPause(bool value)
        {
            if (value == paused) return;
            paused = value;
            if (!started) return;
            if(Application.platform==RuntimePlatform.Android&&batteryEvidence.Valid&&!ObserveBattery(true))RejectBattery();
            if (value)
            {
                seenPause = true;
                if (activeTarget != 0)
                {
                    AbortWindow("A pause interrupted the window. Capture it again in the foreground.");
                }
            }
            else if (seenPause)
            {
                seenPause = false;
                pauseCycles++;
                show = true;
            }
        }

        private void OnApplicationFocus(bool focused)
        {
            if(started&&Application.platform==RuntimePlatform.Android&&batteryEvidence.Valid&&!ObserveBattery(true))RejectBattery();
            if(!focused&&activeTarget!=0)AbortWindow("Focus changed; capture the foreground window again.");
        }
        private void OnDisable()
        {
            if(activeTarget!=0)AbortWindow("Capture disabled; start the window again.");
            else RestoreFrameRate();
            verifiedHash="";artifactCheck=null;verifyingHash="";
            if(started&&Application.platform==RuntimePlatform.Android)
            {batteryEvidence.Invalidate();status="QA capture was disabled; clear the current physical sample.";}
        }

        // Explicit new sample: clear in-memory evidence and review ticks
        // only, never delete an exported receipt. Reverify APK for new sample.
        private void ResetCapture()
        {
            if(activeTarget!=0||artifactCheck!=null)return;
            sampler.Cancel();RestoreFrameRate();batteryEvidence.Reset();
            Array.Clear(windows,0,windows.Length);Array.Clear(uiWindows,0,uiWindows.Length);
            Array.Clear(reviewed,0,reviewed.Length);Array.Clear(uiReviewed,0,uiReviewed.Length);
            started=physical=seenPause=false;uiTier=pauseCycles=reachabilityChanges=0;
            captureStarted=0;batteryStart=-1;batteryStatusStart="";
            verifiedHash=verifyingHash="";
            status="New capture ready. Existing exported files have not been deleted.";
        }

        private void RestoreFrameRate()
        {
            if (!restoreFrameRate) return;
            Application.targetFrameRate = originalTarget;
            restoreFrameRate = false;
        }

        private void OnGUI()
        {
            if (!Application.isEditor && !Debug.isDebugBuild) return;
            if (!show)
            {
                // During measurement this target is omitted entirely.
                if (activeTarget == 0 && GUI.Button(new Rect(8, 8, 88, 34), "QA capture")) show = true;
                return;
            }

            var width = Mathf.Min(510, Screen.width - 16);
            var height = Mathf.Min(463, Screen.height - 54);
            if (width < 150 || height < 100) return;
            GUILayout.BeginArea(new Rect(8, 8, width, height), GUI.skin.box);
            GUILayout.Label("Hokmnameh device QA");
            scroll = GUILayout.BeginScrollView(scroll);
            GUI.enabled = !started;
            aliasIndex = GUILayout.SelectionGrid(aliasIndex, Aliases, 2);
            GUILayout.Label("Candidate commit");
            candidateCommit = GUILayout.TextField(candidateCommit, 40);
            GUILayout.Label("Installed artifact SHA-256");
            apkSha256 = GUILayout.TextField(apkSha256, 64);
            GUI.enabled = true;
            if (Application.platform == RuntimePlatform.Android)
            {
                GUI.enabled=artifactCheck==null && activeTarget==0 && IsHex(apkSha256,64);
                if(GUILayout.Button(ArtifactReady?"Recheck installed APK":"Verify installed APK")) VerifyArtifact();
            }
            GUI.enabled=artifactCheck==null && ArtifactReady && BatteryEvidenceEligible;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Capture 30 FPS")) StartWindow(30);
            if (GUILayout.Button("Capture 60 FPS")) StartWindow(60);
            GUILayout.EndHorizontal();
            GUI.enabled=true;
            GUILayout.Label("30 FPS: " + Describe(windows[0]) + "   60 FPS: " + Describe(windows[1]));
            GUILayout.Label("Pause/resume: " + pauseCycles + "   Reachability changes: " + reachabilityChanges);
            GUI.enabled=started&&activeTarget==0&&artifactCheck==null;
            if(GUILayout.Button("Clear current sample (keep exported files)"))ResetCapture();
            GUI.enabled=true;
            GUI.enabled=windows[0]!=null&&windows[1]!=null&&activeTarget==0;
            physical = GUILayout.Toggle(physical, "Reviewed on a physical Android device");
            for (int i = 0; i < reviewed.Length; i++) reviewed[i] = GUILayout.Toggle(reviewed[i], Checks[i]);
            GUILayout.Label("S06 UI cohort tier (reviewer classification, not automatic)");
            uiTier=GUILayout.SelectionGrid(uiTier,UiTiers,4);
            for(int i=0;i<uiReviewed.Length;i++)uiReviewed[i]=GUILayout.Toggle(uiReviewed[i],UiChecks[i]);
            GUI.enabled=true;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Hide to perform the drill")) show = false;
            GUI.enabled = windows[0] != null && windows[1] != null && activeTarget == 0 && artifactCheck==null && ArtifactReady && BatteryEvidenceEligible;
            if (GUILayout.Button("Export local evidence")) Export();
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            GUILayout.Label(status);
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void Export()
        {
            if(paused||!Application.isFocused||activeTarget!=0||windows[0]==null||windows[1]==null||artifactCheck!=null||!ArtifactReady)return;
            if(!ObserveBattery(true)){RejectBattery();return;}
            var evidence = new Capture
            {
                alias = Aliases[aliasIndex],
                candidateCommit = candidateCommit,
                apkSha256 = apkSha256,
                measuredAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                unityVersion = Application.unityVersion,
                platform = Application.platform == RuntimePlatform.Android ? "android" : "editor-or-other",
                physicalConfirmedByReviewer = physical,
                installedApkHashMatched = Application.platform == RuntimePlatform.Android && ArtifactReady,
                windows = windows,
                batteryStartPercent = batteryStart,
                batteryEndPercent = ReadBattery(),
                batteryStartStatus = batteryStatusStart,
                batteryEndStatus = SystemInfo.batteryStatus.ToString(),
                captureSeconds = Time.realtimeSinceStartupAsDouble - captureStarted,
                pauseResumeCycles = pauseCycles,
                reachabilityChanges = reachabilityChanges,
                reviewerChecks = reviewed
            };
            try
            {
                byte[] capture=Encoding.UTF8.GetBytes(JsonUtility.ToJson(evidence,true));
                string folder=QaEvidencePair.Write(Application.persistentDataPath,evidence.alias,capture,captureHash=>
                {
                    var uiProfile=new UiProfile
                    {
                        alias=evidence.alias,candidateCommit=evidence.candidateCommit,apkSha256=evidence.apkSha256,
                        captureSha256=captureHash,unityVersion=evidence.unityVersion,tier=UiTiers[uiTier],
                        reportedSystemMemoryMiB=SystemInfo.systemMemorySize,windows=uiWindows,reviewerChecks=uiReviewed
                    };
                    return Encoding.UTF8.GetBytes(JsonUtility.ToJson(uiProfile,true));
                });
                status = "Local S13/S06 pair exported in hokm-qa-evidence/"+Path.GetFileName(folder)+
                    "; independent review still required.";
            }
            catch (IOException)
            {
                status = "Evidence could not be written.";
            }
            catch (UnauthorizedAccessException)
            {
                status = "Evidence storage was unavailable.";
            }
            catch (ArgumentException)
            {
                status = "Evidence pair was invalid or exceeded the local size bound.";
            }
        }

        // Profiler counters describe Unity allocator pools, not GPU/PSS,
        // Java heap or device peak memory. A zero counter means unavailable.
        // Query them only outside measured intervals.
        private static UiObservation ReadUiObservation()
        {
            var r=Screen.safeArea;
            var dpi=Screen.dpi;
            var result=new UiObservation{width=Screen.width,height=Screen.height,
                safeLeft=r.xMin,safeBottom=r.yMin,safeRight=r.xMax,safeTop=r.yMax,
                dpi=QaGeometrySnapshot.NormalizeDpi(dpi)};
            result.allocatedBytes=Profiler.GetTotalAllocatedMemoryLong();
            result.reservedBytes=Profiler.GetTotalReservedMemoryLong();
            return result;
        }

        private static QaGeometrySnapshot Geometry(UiObservation initial)=>new QaGeometrySnapshot(
            initial.width,initial.height,initial.safeLeft,initial.safeBottom,initial.safeRight,initial.safeTop,initial.dpi);

        private static bool SameUiGeometry(UiObservation initial)
        {
            if(initial==null)return false;
            var r=Screen.safeArea;
            return Geometry(initial).Matches(new QaGeometrySnapshot(Screen.width,Screen.height,
                r.xMin,r.yMin,r.xMax,r.yMax,Screen.dpi));
        }

        private static bool IsHex(string value, int count)
        {
            if (value.Length != count) return false;
            foreach (var digit in value)
                if (!(digit >= '0' && digit <= '9' || digit >= 'a' && digit <= 'f')) return false;
            return true;
        }

        private static float ReadBattery()
        {
            var sample = SystemInfo.batteryLevel;
            return sample >= 0f && sample <= 1f ? sample * 100f : -1f;
        }

        private static string Describe(QaFrameMeasurement window) => window == null ? "pending" :
            window.p95FrameMs.ToString("F1", CultureInfo.InvariantCulture) + " ms p95";
    }
}
#endif
