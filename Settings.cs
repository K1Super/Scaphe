using System.IO;
using System.Text.Json;

namespace Scaphe;

internal sealed class Settings
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Topmost { get; set; } = true;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Scaphe",
        "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 配置损坏时退回默认值，工具本身不应因读取失败而无法启动。
        }

        return new Settings();
    }

    /// <summary>先写临时文件再整体替换，避免写入中断留下不完整的配置文件。</summary>
    public void Save()
    {
        string path = FilePath;
        string temporaryPath = path + ".tmp";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, SerializerOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 位置属于非关键状态，写入失败时保持静默以免打断使用。
            DeleteTemporaryFile(temporaryPath);
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件清理失败不影响下次启动，主配置仍保持上一次的有效内容。
        }
    }
}
