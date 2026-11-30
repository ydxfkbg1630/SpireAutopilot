using System.Reflection;

namespace SpireAutopilot;

internal static class OfficialSolver
{
    private static readonly Version MinimumVersion = new(1, 0, 3);
    private static Type? controller;

    internal static Type? FindController()
    {
        if (controller != null) return controller;

        // Compatibility builds can expose the same type names, even when inactive.
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            AssemblyName identity = assembly.GetName();
            if (identity.Name != "CombatSolver" || identity.Version < MinimumVersion)
                continue;
            if (assembly.GetType("CombatSolver.SolverController", false) is { } candidate)
                return controller = candidate;
        }

        return null;
    }
}
