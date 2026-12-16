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

    public bool Save()
    {
        lock (Gate)
        {
            var temporary = Path + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, Path, true);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info($"保存配置失败: {ex.Message}");
                try { File.Delete(temporary); } catch { }
                return false;
            }
        }
    }
}
