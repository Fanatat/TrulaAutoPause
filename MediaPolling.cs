namespace TrulaAutoPause;

internal static class MediaPolling
{
    public static async Task RunAsync(Func<CancellationToken, Task> refresh, TimeSpan interval, Action<string> log,
        CancellationToken token)
    {
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await refresh(token);
                }
                catch (Exception error)
                {
                    if (token.IsCancellationRequested)
                        return;
                    log($"Список медиасессий Windows временно недоступен ({error.GetType().Name}).");
                }
                await Task.Delay(interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
