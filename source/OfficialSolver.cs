using System.Reflection;

namespace SpireAutopilot;

internal static class OfficialSolver
{
    private static readonly Version MinimumVersion = new(1, 0, 10);
    private static Type? controller;

    internal static Type? FindController()
    {
        if (controller != null) return controller;

        Type? upstream = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            AssemblyName identity = assembly.GetName();
            if (identity.Name is not ("CombatSolverSpireCompat" or "CombatSolver")
                || identity.Version is not { } version || version < MinimumVersion
                || assembly.GetType("CombatSolver.SolverController", false) is not { } candidate)
                continue;
            if (identity.Name == "CombatSolverSpireCompat")
                return controller = candidate;

            upstream = candidate;
        }

        return controller = upstream;
    }
}
