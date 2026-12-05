namespace RedlightShell;

internal static class AppIconLayout
{
    internal static (int Count, int Stride) Fit(int apps, double available)
    {
        const int apart = 22;
        const int overlapping = 11;
        const int limit = 12;
        if (apps * (double)apart - 4 <= available)
            return (apps, apart);
        return (apps > limit ? limit - 1 : apps, overlapping);
    }
}
