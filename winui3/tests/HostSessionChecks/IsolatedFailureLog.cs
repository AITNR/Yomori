using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Yomori.Services;

// This file is linked only into checks that compile their own copy of FailureLog.
internal static class IsolatedFailureLog
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "The test projection library must isolate its own logger before any linked code runs.")]
    internal static void Initialize()
    {
        var root = Path.Combine(Path.GetTempPath(), "Yomori-Checks-" + Guid.NewGuid().ToString("N"));
        FailureLog.Configure(Path.Combine(root, "logs"), Path.Combine(root, "emergency"));
    }
}
