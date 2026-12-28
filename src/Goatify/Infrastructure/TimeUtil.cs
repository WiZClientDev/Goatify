namespace Goatify.Infrastructure;

public static class TimeUtil
{
    public static string Format(int milliseconds)
    {
        if (milliseconds < 0) milliseconds = 0;
        var total = (int)(milliseconds / 1000);
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var seconds = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }
}
