using System.Text.Json;

namespace Snap2Board;

internal sealed class Config
{
    public string Token { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 28642;
    public long Cursor { get; set; }

    private static readonly object Gate = new();

    private static string Path => System.IO.Path.Combine(AppLog.Root, "config.json");

    public static Config Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(Path)) ?? new Config();
            }
        }
        catch
        {
        }
        return new Config();
    }

    public void Save()
    {
        lock (Gate)
        {
            try
            {
                File.WriteAllText(Path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                // 以前这里静默失败，游标存不下去会表现为「重启后又从头补课一遍」
                AppLog.Info($"保存配置失败: {ex.Message}");
            }
        }
    }
}
