using System.Text.Json;
using System.Text.Json.Nodes;

namespace Swoop.Ui;

public static class SettingsSave
{
    /// <summary>Keeps the model choice for next time, leaving the rest of the file's settings as they are.</summary>
    public static void SaveModel(this Settings settings, string? path = null) => Save(path, ("Model", settings.Model));

    /// <summary>Keeps the reasoning level, likewise.</summary>
    public static void SaveEffort(this Settings settings, string? path = null) => Save(path, ("Effort", settings.Effort));

    /// <summary>Keeps whether "Swoop" must be said, likewise.</summary>
    public static void SaveVoice(this Settings settings, string? path = null) => Save(path, ("NeedSwoopFirst", settings.NeedSwoopFirst));

    /// <summary>Keeps whether replies are read out, likewise.</summary>
    public static void SaveSpeak(this Settings settings, string? path = null) => Save(path, ("SpeakReplies", settings.SpeakReplies));

    /// <summary>Keeps whether team mode is on, likewise.</summary>
    public static void SaveTeam(this Settings settings, string? path = null) => Save(path, ("TeamMode", settings.TeamMode));

    static void Save(string? path, params (string Key, JsonNode Value)[] changes)
    {
        path ??= Settings.DefaultPath;
        JsonObject json = [];
        if (File.Exists(path))
            json = JsonNode.Parse(File.ReadAllText(path), null,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        foreach (var (key, value) in changes)
        {
            foreach (var old in json.Select(p => p.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
                json.Remove(old);
            json[key] = value;
        }
        File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
