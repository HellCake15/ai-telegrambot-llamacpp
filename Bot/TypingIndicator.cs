using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace AITelegramBot;

/// <summary>
/// Держит в чате индикатор «печатает…», пока модель думает над ответом.
/// Telegram сам гасит его примерно через 5 секунд, поэтому обновляем каждые 4.
/// </summary>
internal sealed class TypingIndicator : IDisposable
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(4);
    private readonly ITelegramBotClient _bot;
    private readonly long _chatId;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public TypingIndicator(ITelegramBotClient bot, long chatId)
    {
        _bot = bot;
        _chatId = chatId;
    }

    public void Start()
    {
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await _bot.SendChatAction(_chatId, ChatAction.Typing, cancellationToken: token)
                        .ConfigureAwait(false);
                    await Task.Delay(RefreshEvery, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // штатное завершение
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⌨️ индикатор: {ex.Message}");
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        _cts.Cancel();
        // не блокируем ответ: токен освободим, когда фоновый цикл закончится
        _ = _loop.ContinueWith(_ => _cts.Dispose(), TaskScheduler.Default);
    }
}
