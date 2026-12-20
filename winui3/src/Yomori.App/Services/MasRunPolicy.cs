using System.Text.Json.Nodes;

namespace Yomori.Services;

// The launch policy is fixed by the component manifest; page values such as UseAdmin
// never reach these decisions.
internal static class MasRunPolicy
{
    internal const int PolicyVersion = 1;
    internal const string Ordinary = "ordinary";
    internal const string InheritAdmin = "inherit-admin";

    internal static string ExecutionPrivilege(bool inheritAdmin) =>
        inheritAdmin ? InheritAdmin : Ordinary;

    internal static void ApplyExecutionProfile(JsonObject request, bool inheritAdmin)
    {
        request["execution_privilege"] = ExecutionPrivilege(inheritAdmin);
        request["policy_version"] = PolicyVersion;
    }

    internal static bool AllowsServicePlugins(bool inheritAdmin, int serviceCount) =>
        !inheritAdmin || serviceCount == 0;

    internal static bool WorkerTokenAccepted(bool inheritAdmin, bool elevated, bool localSystem)
    {
        if (localSystem) return false;
        return inheritAdmin ? elevated : !elevated;
    }
}
