namespace TrulaAutoPause;

internal sealed record AudioApplication(string Path, string Name)
{
    public override string ToString() => Name;
}

internal interface IAudioLevel : IDisposable
{
    float Volume { get; set; }
}

internal sealed class DuckingLease : IDisposable
{
    private const float MixerTolerance = .006f;
    private const int FadeSteps = 10;
    private readonly Level[] levels;

    public DuckingLease(IReadOnlyList<IAudioLevel> sessions)
    {
        try
        {
            levels = sessions.Select(session => new Level(session)).ToArray();
        }
        catch
        {
            foreach (IAudioLevel session in sessions)
                session.Dispose();
            throw;
        }
    }

    public Task FadeAsync(int percent) => FadeToAsync(percent / 100f, restore: false);
    public Task RestoreAsync() => FadeToAsync(1f, restore: true);

    private async Task FadeToAsync(float factor, bool restore)
    {
        foreach (Level level in levels)
            level.From = level.LastWritten;

        for (int step = 1; step <= FadeSteps; step++)
        {
            bool adjusted = false;
            foreach (Level level in levels)
            {
                if (!level.Owned)
                    continue;

                try
                {
                    if (Math.Abs(level.Session.Volume - level.LastWritten) > MixerTolerance)
                    {
                        level.Owned = false;
                        continue;
                    }

                    float target = level.Original * factor;
                    float value = level.From + (target - level.From) * step / FadeSteps;
                    level.Session.Volume = value;
                    level.LastWritten = value;
                    adjusted = true;
                }
                catch when (restore)
                {
                    // A device or session that disappeared must not prevent restoring the others.
                    level.Owned = false;
                }
            }
            if (!adjusted)
                return;
            if (step < FadeSteps)
                await Task.Delay(45);
        }
    }

    public void Dispose()
    {
        foreach (Level level in levels)
            level.Session.Dispose();
    }

    private sealed class Level
    {
        public Level(IAudioLevel session)
        {
            Session = session;
            Original = LastWritten = session.Volume;
        }

        public IAudioLevel Session { get; }
        public float Original { get; }
        public float LastWritten { get; set; }
        public float From { get; set; }
        public bool Owned { get; set; } = true;
    }
}
