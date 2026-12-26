using Avalonia.Threading;
using PDM.App.AiApps;
using PDM.App.Avalonia.Views;

namespace PDM.App.Avalonia.Services;

/// <summary>Shows an AI app's request in a window of its own, in front of the user.</summary>
public sealed class AiPromptView : IAiPrompt
{
    /// <inheritdoc />
    public async Task<AiPromptAnswer> AskAsync(AiPrompt prompt, CancellationToken cancellationToken)
    {
        AiPromptAnswer answer = await DownloadPrompts.ShowOnUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new AiRequestDialog(prompt);
            await using CancellationTokenRegistration close =
                cancellationToken.Register(() => Dispatcher.UIThread.Post(dialog.Close));
            return await new AttentionPin(dialog).ShowUnownedAsync(() => dialog.Answer).ConfigureAwait(true);
        }).ConfigureAwait(false);

        if (!answer.Accepted)
        {
            cancellationToken.ThrowIfCancellationRequested(); // closed for the user, not by them
        }

        return answer;
    }
}
