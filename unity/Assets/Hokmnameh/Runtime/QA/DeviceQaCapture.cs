#if UNITY_EDITOR || (DEVELOPMENT_BUILD && HOKM_QA_DEVICE_CAPTURE)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Add explicitly to the QA-only scene. Retail builds do not contain the
    // overlay. It has no access to credentials, cards, traffic or device IDs.
    public sealed class DeviceQaCapture : MonoBehaviour
    {
        private const string Schema = "hokmnameh-s13-device-capture-v1";
        private const double WindowSeconds = 30;
        private const int SampleLimit = 18000;
        private static readonly string[] Aliases = { "device-a", "device-b", "device-c", "device-d" };
        private static readonly string[] Checks =
        {
            "Persian labels and layout inspected", "English labels and layout inspected",
            "Foreground resume preserves the same seat", "Reconnect preserves the same seat and turn"
        };

        [Serializable]
        private sealed class FrameWindow
        {
            public int targetFps;
            public int measuredFrames;
            public double measuredSeconds;
            public double p95FrameMs;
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
            public FrameWindow[] windows;
            public float batteryStartPercent;
            public float batteryEndPercent;
            public string batteryStartStatus;
            public string batteryEndStatus;
            public double captureSeconds;
            public int pauseResumeCycles;
            public int reachabilityChanges;
            public bool[] reviewerChecks;
        }

        private readonly List<double> frames = new List<double>(4096);
        private readonly bool[] reviewed = new bool[4];
        private readonly FrameWindow[] windows = new FrameWindow[2];
        private string candidateCommit = "";
        private string apkSha256 = "";
        private string status = "Enter the evidence identifiers, then start a cohort sample.";
        private int aliasIndex, originalTarget, activeTarget, pauseCycles, reachabilityChanges;
        private bool physical, paused, seenPause, started, show = true, restoreFrameRate;
        private double captureStarted, windowStarted;
        private float batteryStart;
        private string batteryStatusStart;
        private NetworkReachability lastReachability;
        private Vector2 scroll;

        private void Awake() => originalTarget = Application.targetFrameRate;

        private void StartWindow(int target)
        {
            if (paused || !IsHex(candidateCommit, 40) || !IsHex(apkSha256, 64))
            {
                status = "The foreground capture requires the 40-character commit and 64-character artifact hashes.";
                return;
            }
            if (!started)
            {
                started = true;
                captureStarted = Time.realtimeSinceStartupAsDouble;
                batteryStart = ReadBattery();
                batteryStatusStart = SystemInfo.batteryStatus.ToString();
                lastReachability = Application.internetReachability;
            }
            // Collect player frame intervals at both explicit settings; the
            // observed frame time still reflects device and platform limits.
            if (!restoreFrameRate) originalTarget = Application.targetFrameRate;
            restoreFrameRate = true;
            Application.targetFrameRate = target;
            activeTarget = target;
            frames.Clear();
            windows[target == 30 ? 0 : 1] = null;
            windowStarted = Time.realtimeSinceStartupAsDouble;
            show = false; // Do not render the overlay during a frame sample.
            status = "Measuring frames";
        }

        private void Update()
        {
            if (!started) return;
            var reachability = Application.internetReachability;
            if (reachability != lastReachability)
            {
                reachabilityChanges++;
                lastReachability = reachability;
            }
            if (activeTarget == 0 || paused) return;
            double elapsed = Time.realtimeSinceStartupAsDouble - windowStarted;
            // Skip the first second after switching the frame target.
            if (elapsed >= 1 && frames.Count < SampleLimit)
            {
                double value = Time.unscaledDeltaTime * 1000.0;
                if (value > 0 && !double.IsInfinity(value)) frames.Add(value);
            }
            if (elapsed < 1 + WindowSeconds && frames.Count < SampleLimit) return;
            show = true;
            if (elapsed < 1 + WindowSeconds || frames.Count == 0)
            {
                activeTarget = 0;
                RestoreFrameRate();
                status = "The bounded window was incomplete.";
                return;
            }

            frames.Sort();
            windows[activeTarget == 30 ? 0 : 1] = new FrameWindow
            {
                targetFps = activeTarget,
                measuredFrames = frames.Count,
                measuredSeconds = elapsed - 1,
                p95FrameMs = frames[(int)Math.Ceiling(frames.Count * 0.95) - 1]
            };
            activeTarget = 0;
            RestoreFrameRate();
            status = "Window captured. Review lifecycle and network separately.";
        }

        private void OnApplicationPause(bool value)
        {
            if (value == paused) return;
            paused = value;
            if (!started) return;
            if (value)
            {
                seenPause = true;
                if (activeTarget != 0)
                {
                    activeTarget = 0;
                    frames.Clear();
                    RestoreFrameRate();
                    show = true;
                    status = "A pause interrupted the window. Capture it again in the foreground.";
                }
            }
            else if (seenPause)
            {
                seenPause = false;
                pauseCycles++;
                show = true;
            }
        }

        private void OnDisable() => RestoreFrameRate();

        private void RestoreFrameRate()
        {
            if (!restoreFrameRate) return;
            Application.targetFrameRate = originalTarget;
            restoreFrameRate = false;
        }

        private void OnGUI()
        {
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
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Capture 30 FPS")) StartWindow(30);
            if (GUILayout.Button("Capture 60 FPS")) StartWindow(60);
            GUILayout.EndHorizontal();
            GUILayout.Label("30 FPS: " + Describe(windows[0]) + "   60 FPS: " + Describe(windows[1]));
            GUILayout.Label("Pause/resume: " + pauseCycles + "   Reachability changes: " + reachabilityChanges);
            physical = GUILayout.Toggle(physical, "Reviewed on a physical Android device");
            for (int i = 0; i < reviewed.Length; i++) reviewed[i] = GUILayout.Toggle(reviewed[i], Checks[i]);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Hide to perform the drill")) show = false;
            GUI.enabled = windows[0] != null && windows[1] != null && activeTarget == 0;
            if (GUILayout.Button("Export local evidence")) Export();
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            GUILayout.Label(status);
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void Export()
        {
            var evidence = new Capture
            {
                alias = Aliases[aliasIndex],
                candidateCommit = candidateCommit,
                apkSha256 = apkSha256,
                measuredAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                unityVersion = Application.unityVersion,
                platform = Application.platform == RuntimePlatform.Android ? "android" : "editor-or-other",
                physicalConfirmedByReviewer = physical,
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
                File.WriteAllText(Path.Combine(Application.persistentDataPath, "hokm-qa-" + evidence.alias + ".json"),
                    JsonUtility.ToJson(evidence, true));
                status = "Evidence exported to the application's local data directory.";
            }
            catch (IOException)
            {
                status = "Evidence could not be written.";
            }
            catch (UnauthorizedAccessException)
            {
                status = "Evidence storage was unavailable.";
            }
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

        private static string Describe(FrameWindow window) => window == null ? "pending" :
            window.p95FrameMs.ToString("F1", CultureInfo.InvariantCulture) + " ms p95";
    }
}
#endif
