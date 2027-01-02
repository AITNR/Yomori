using Yomori.Contracts;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>Holds the exact snapshot and accepted setup shown to this dialog.</summary>
internal sealed class InitWizardController(IWizardPage page) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private WizardProgress? _result;
    internal Snapshot Basis { get; private set; } = page.WizardSnapshot ?? throw new InvalidOperationException("请先接入后台。");
    internal bool Closed => _lifetime.IsCancellationRequested;
    internal bool CanSubmitIni => _result is { State: "ini-required", Version.Length: > 0 };

    internal async Task<bool> ChooseAsync(bool upload)
    {
        if (Closed || !await page.SaveWizardChoiceAsync(Basis, upload) || Closed || page.WizardSnapshot is not { } view ||
            view.Position.Epoch != Basis.Position.Epoch || view.Revision != Basis.Revision ||
            view.Profile?.Policy?.UploadChoice != upload) return false;
        Basis = view;
        return true;
    }

    internal async Task<WizardProgress> RunAsync(string? text, IProgress<WizardProgress> progress)
    {
        var token = _lifetime.Token;
        token.ThrowIfCancellationRequested();
        WizardSupplement? supplement = null;
        if (text != null)
        {
            if (!CanSubmitIni || string.IsNullOrWhiteSpace(text) || text.Length > 65536) throw new InvalidDataException();
            supplement = new(_result!.Operation, _result.Version!, text);
        }
        _result = null;
        var outcome = await page.ConfirmWizardSetupAsync(Basis, supplement, progress, token);
        token.ThrowIfCancellationRequested();
        return _result = outcome;
    }

    internal async Task<bool> CompleteAsync() => !Closed && _result is { State: "ready" } result &&
        await page.CompleteWizardAsync(Basis, result.Operation) && !Closed;

    public void Dispose()
    {
        if (Closed) return;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
