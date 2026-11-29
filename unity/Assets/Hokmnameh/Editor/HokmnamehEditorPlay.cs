#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class HokmnamehEditorPlay
{
    private const string ScenePath = "Assets/Scenes/Hokmnameh.unity";

    [MenuItem("Hokmnameh/Play Prototype in Unity")]
    public static void Play()
    {
        if (EditorApplication.isPlaying) return;
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (File.Exists(ScenePath))
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        else
            HokmnamehSetup.Generate();

        // Launcher is bootstrapped by RuntimeInitializeOnLoadMethod after scene load.
        EditorApplication.isPlaying = true;
        Debug.Log("Hokmnameh prototype started in Unity Play Mode.");
    }
}
#endif
