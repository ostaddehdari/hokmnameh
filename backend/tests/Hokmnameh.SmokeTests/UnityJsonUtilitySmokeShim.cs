// .NET smoke only: Unity's JsonUtility operates on serializable fields.
// This is not a replacement for Unity runtime serialization/device QA.
namespace UnityEngine
{
    internal static class JsonUtility
    {
        private static readonly System.Text.Json.JsonSerializerOptions Options = new() { IncludeFields = true };
        internal static string ToJson<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, Options);
        internal static T FromJson<T>(string json)
        {
            try { return System.Text.Json.JsonSerializer.Deserialize<T>(json, Options)!; }
            catch (System.Text.Json.JsonException e) { throw new System.ArgumentException("Invalid JSON", e); }
        }
    }
}
