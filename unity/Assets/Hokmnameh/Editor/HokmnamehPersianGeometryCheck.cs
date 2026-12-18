#if UNITY_EDITOR
using System;
using Hokmnameh.Unity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class HokmnamehPersianGeometryCheck
{
    [MenuItem("Hokmnameh/QA/Check S06 Persian Geometry")]
    public static void Check()
    {
        if(EditorApplication.isPlayingOrWillChangePlaymode||EditorApplication.isCompiling||EditorApplication.isUpdating)
        {
            Debug.LogError("S06_PERSIAN_GEOMETRY_BLOCKED: settled Edit Mode required.");
            return;
        }
        Scene preview=default;
        GameObject root=null;
        int cases=0;
        bool cleaned=true;
        try
        {
            preview=EditorSceneManager.NewPreviewScene();
            root=new GameObject("S06 temporary preview",typeof(RectTransform));
            SceneManager.MoveGameObjectToScene(root,preview);
            var canvas=root.AddComponent<Canvas>();
            canvas.renderMode=RenderMode.WorldSpace;
            ((RectTransform)root.transform).sizeDelta=new Vector2(1024,512);
            cases=S06PersianGeometryQa.Run(root.transform);
        }
        catch(InvalidOperationException e){Debug.LogError("S06_PERSIAN_GEOMETRY_BLOCKED: "+e.Message);}
        catch(Exception e){Debug.LogError("S06_PERSIAN_GEOMETRY_BLOCKED: "+e.GetType().Name);}
        finally
        {
            try{if(root!=null)UnityEngine.Object.DestroyImmediate(root);}
            catch{cleaned=false;}
            try{if(preview.IsValid()&&!EditorSceneManager.ClosePreviewScene(preview))cleaned=false;}
            catch{cleaned=false;}
        }
        if(!cleaned)Debug.LogError("S06_PERSIAN_GEOMETRY_BLOCKED: temporary preview cleanup.");
        else if(cases==3)Debug.Log("S06_PERSIAN_GEOMETRY_EDITOR_CHECK: 3 synthetic text cases, actual uGUI mesh; visual, RTL, accessibility and device review remain.");
    }
}
#endif
