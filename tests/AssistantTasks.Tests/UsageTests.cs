namespace AssistantTasks.Tests;

/// <summary>The weekly headroom guard's two readers (0.1.1): a fractional read_at, and opening with share-delete.</summary>
public class UsageTests
{
    private static string Folder() => TestTemp.NewFolder("usage");

    private const string Record =
        "{\"read_at\": 1797238777.24, \"rate_limits\": {\"seven_day\": {\"used_percentage\": 41, \"resets_at\": 1797584400}}}";

    [Fact]
    public void A_fractional_read_at_is_the_reading_time_not_the_files()
    {
        var path = Path.Combine(Folder(), "usage.json");
        File.WriteAllText(path, Record);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var reading = Usage.FromStatusline(path, null)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797238777240).LocalDateTime, reading.Read);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797584400).LocalDateTime, reading.Resets);
        Assert.Equal(41, reading.Used);
        Assert.Equal("statusline", reading.From);
    }

    [Fact]
    public void Both_readers_open_with_share_delete()
    {
        var folder = Folder();
        var record = Path.Combine(folder, "usage.json");
        var report = Path.Combine(folder, "claude-usage.json");
        File.WriteAllText(record, Record);
        File.WriteAllText(report, "{\"limit_week\": {\"used\": 30, \"used_read\": \"2026-12-14T07:30:00\", \"next\": \"2026-12-18T09:00:00\"}}");

        // Another handle with delete access (as a writer renaming or deleting the file has, here DeleteOnClose's): a
        // reader opening with File.ReadAllText (share Read only) gets a sharing violation; these read through it.
        using (new FileStream(record, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))
        {
            Assert.Throws<IOException>(() => File.ReadAllText(record));
            Assert.Equal(41, Usage.FromStatusline(record, null)!.Used);
        }
        using (new FileStream(report, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))
            Assert.Equal(30, Usage.FromReport(report, null)!.Used);
        Assert.False(File.Exists(record));
    }

    [Fact]
    public void A_record_held_without_sharing_is_no_reading_and_says_why()
    {
        var path = Path.Combine(Folder(), "usage.json");
        File.WriteAllText(path, Record);
        var said = new List<string>();
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(Usage.FromStatusline(path, said.Add));
        Assert.Contains("doesn't read", Assert.Single(said));
    }
}
