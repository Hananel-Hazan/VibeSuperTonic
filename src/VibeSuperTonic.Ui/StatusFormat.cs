namespace VibeSuperTonic.Ui;

internal static class StatusFormat
{
    public static string FormatThreads(int intraOpThreads) =>
        intraOpThreads == 0 ? "auto" : $"{intraOpThreads} threads";
}
