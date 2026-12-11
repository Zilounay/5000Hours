namespace _5000Hours.Configuration;

public sealed class WikiSyncOptions
{
    public string ApiUrl { get; set; } = "https://escapefromtarkov.fandom.com/api.php";
    public int DailyRunHourUtc { get; set; } = 3;
}
