using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Boxes.Core.Domain;
using Boxes.Core.Engines;

namespace Boxes.Roslyn.Extraction;

/// <summary>
/// Correlates files mapped to Component A and Component B across the last N git commits
/// to compute temporal co-change volatility scores in [0.0, 1.0].
/// </summary>
public static class GitVolatilityProfiler
{
    public static ImmutableDictionary<(ComponentId Source, ComponentId Target), UnitInterval> ComputeCoChangeScores(
        string? repoDirectory,
        IReadOnlyDictionary<string, ComponentId> relativeFileToComponent,
        int maxCommits = 100)
    {
        if (string.IsNullOrWhiteSpace(repoDirectory)
            || !Directory.Exists(repoDirectory)
            || relativeFileToComponent.Count == 0
            || maxCommits <= 0)
        {
            return ImmutableDictionary<(ComponentId, ComponentId), UnitInterval>.Empty;
        }

        var commits = ReadGitCommitFiles(repoDirectory!, maxCommits);
        if (commits.Count == 0)
        {
            return ImmutableDictionary<(ComponentId, ComponentId), UnitInterval>.Empty;
        }

        var componentCommitCounts = new Dictionary<ComponentId, int>();
        var pairSharedCommits = new Dictionary<(ComponentId, ComponentId), int>();

        foreach (var changedFiles in commits)
        {
            var touchedComponents = new HashSet<ComponentId>();
            foreach (var file in changedFiles)
            {
                var normalized = NormalizeRelPath(file);
                if (relativeFileToComponent.TryGetValue(normalized, out var compId))
                {
                    touchedComponents.Add(compId);
                }
            }

            foreach (var c in touchedComponents)
            {
                componentCommitCounts[c] = componentCommitCounts.GetValueOrDefault(c) + 1;
            }

            var list = touchedComponents.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = 0; j < list.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    var key = (list[i], list[j]);
                    pairSharedCommits[key] = pairSharedCommits.GetValueOrDefault(key) + 1;
                }
            }
        }

        var scores = ImmutableDictionary.CreateBuilder<(ComponentId, ComponentId), UnitInterval>();
        foreach (var kv in pairSharedCommits)
        {
            int cA = componentCommitCounts.GetValueOrDefault(kv.Key.Item1);
            int cB = componentCommitCounts.GetValueOrDefault(kv.Key.Item2);
            int union = cA + cB - kv.Value;
            if (union <= 0)
            {
                union = Math.Max(1, kv.Value);
            }

            scores[kv.Key] = TelemetryMath.ComputeCoChangeScore(
                NonNegativeCount.From(Math.Min(kv.Value, 10_000_000)),
                NonNegativeCount.From(Math.Min(union, 10_000_000)));
        }

        return scores.ToImmutable();
    }

    private static List<List<string>> ReadGitCommitFiles(string repoDirectory, int maxCommits)
    {
        var result = new List<List<string>>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = $"log --name-only --pretty=format:---COMMIT--- -n {maxCommits}",
                WorkingDirectory = repoDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return result;
            }

            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(15_000);
            if (proc.ExitCode != 0)
            {
                return result;
            }

            List<string>? current = null;
            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line == "---COMMIT---")
                {
                    current = [];
                    result.Add(current);
                }
                else if (current is not null && line.Length > 0)
                {
                    current.Add(line);
                }
            }
        }
        catch
        {
            // Non-git directory or git unavailable: gracefully degrade to empty volatility overlay.
        }

        return result;
    }

    public static string NormalizeRelPath(string path) =>
        path.Replace('\\', '/').TrimStart('.', '/');
}
