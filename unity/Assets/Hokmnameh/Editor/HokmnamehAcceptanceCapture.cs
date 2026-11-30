#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class HokmnamehAcceptanceCapture
{
    [MenuItem("Hokmnameh/Capture Game View evidence")]
    public static void Capture()
    {
        if (!EditorApplication.isPlaying) return;
        var projectRoot = Directory.GetParent(Application.dataPath).FullName;
        var output = Path.Combine(projectRoot, "Library", "HokmnamehQA");
        Directory.CreateDirectory(output);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");
        var name = $"game-view-{stamp}-{Screen.width}x{Screen.height}";
        ScreenCapture.CaptureScreenshot(Path.Combine(output, name + ".png"));
        File.WriteAllText(Path.Combine(output, name + ".txt"),
            $"UTC={DateTime.UtcNow:O}\nUnity={Application.unityVersion}\n" +
            $"GameView={Screen.width}x{Screen.height}\n" +
            "Review: phone demo / four badges / Persian RTL / guest practice / reconnect.\n" +
            "Mark each PASS, FAIL or NOT RUN after visual inspection.\n" +
            "Redact any real phone number or bearer before sharing screenshots.\n");
        Debug.Log("Hokmnameh Game View capture requested in Library/HokmnamehQA (local Unity project only).");
    }

    [MenuItem("Hokmnameh/Capture Game View evidence", true)]
    private static bool ValidateCapture() => EditorApplication.isPlaying;
}
#endif
