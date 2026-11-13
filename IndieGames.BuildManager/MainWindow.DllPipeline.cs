using IndieGames.BuildManager.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace IndieGames.BuildManager;

public partial class MainWindow
{
    private sealed class DllPipelineState
    {
        public string[] Labels = ["Pending", "Pending", "Pending", "Pending", "Not tested", "Pending", "Pending"];
        public string[] Details = ["No inspection recorded", "No recovery recorded", "No build recorded", "No deployment recorded", "No runtime test recorded", "No shader recovery recorded", "No audio recovery recorded"];
        public DateTime[] Times = new DateTime[7];
    }

    private readonly Dictionary<string, DllPipelineState> _dllPipelineStates = new(StringComparer.OrdinalIgnoreCase);
    private string? _dllPipelineActiveProject;
    private static readonly Brush PipelineGreen = PipelineBrush(0x14, 0x5c, 0x46);
    private static readonly Brush PipelineAmber = PipelineBrush(0x80, 0x55, 0x1b);
    private static readonly Brush PipelineRed = PipelineBrush(0x8b, 0x26, 0x34);
    private static readonly Brush PipelineGrey = PipelineBrush(0x33, 0x41, 0x55);
    private static readonly Brush PipelineBlue = PipelineBrush(0x1d, 0x4e, 0x89);

    private static Brush PipelineBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private const int ShaderRecoveryStage = 5;
    private const int AudioRecoveryStage = 6;

    private void SetMediaRecoveryStatus(IEnumerable<GameProject> games, string archivePrefix,
        string folder, int stage, string status, string detail)
    {
        foreach (var game in games)
        {
            string path = Path.GetFullPath(game.Path);
            string gameFolder = path.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archivePrefix, path[archivePrefix.Length..]
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!;
            if (string.Equals(gameFolder, folder, StringComparison.OrdinalIgnoreCase))
                SetDllPipelineForGame(game, stage, status, detail);
        }
    }

    private void FinishPendingMediaRecovery(bool cancelled)
    {
        foreach (var state in _dllPipelineStates.Values)
        {
            for (int stage = ShaderRecoveryStage; stage <= AudioRecoveryStage; stage++)
            {
                if (state.Labels[stage] != "Running") continue;
                state.Labels[stage] = cancelled ? "Cancelled" : "Failed";
                state.Details[stage] = cancelled ? "Operation cancelled" : "Operation ended before reporting a result. See Build Output.";
                state.Times[stage] = DateTime.Now;
            }
        }
        RefreshDllPipeline();
    }

    private void RefreshDllPipeline()
    {
        if (DllPipelineGame == null || ProjectsGrid == null) return;
        var games = Selected();
        var game = games.Count == 1 ? games[0] : null;
        DllPipelineGame.Text = game == null
            ? games.Count == 0 ? "Select a game" : $"{games.Count} games selected"
            : game.Name;
        var state = game != null && _dllPipelineStates.TryGetValue(game.Path, out var stored)
            ? stored : new DllPipelineState();
        Border[] boxes = [DllStageInspect, DllStageRecover, DllStageBuild, DllStageDeploy, DllStageRuntime, DllStageShader, DllStageAudio];
        TextBlock[] labels = [DllStageInspectStatus, DllStageRecoverStatus, DllStageBuildStatus,
            DllStageDeployStatus, DllStageRuntimeStatus, DllStageShaderStatus, DllStageAudioStatus];
        for (int i = 0; i < boxes.Length; i++)
        {
            string value = state.Labels[i];
            labels[i].Text = value;
            boxes[i].Background = value switch
            {
                "Complete" or "Up to date" or "Not needed" or "Exited normally" => PipelineGreen,
                "Running" => PipelineBlue,
                "Recommended" or "Run again" or "Shader error" or "Review" or "Cancelled" => PipelineAmber,
                "Failed" or "Crashed" => PipelineRed,
                _ => PipelineGrey
            };
            boxes[i].ToolTip = state.Details[i] +
                (state.Times[i] == default ? "" : $"\nLast updated: {state.Times[i]:g}");
        }
        // These action buttons remain available: completion never blocks an explicit retry.
        DllPreviewButton.ToolTip = "Read-only migration preview. " + state.Details[0];
        DllPatchButton.ToolTip = "Manual retry of post-build DLL installation. " + state.Details[3];
    }

    private void SetDllPipelineStage(int index, string label, string detail)
    {
        if (_dllPipelineActiveProject == null) return;
        if (!_dllPipelineStates.TryGetValue(_dllPipelineActiveProject, out var state))
            _dllPipelineStates[_dllPipelineActiveProject] = state = new DllPipelineState();
        state.Labels[index] = label;
        state.Details[index] = detail;
        state.Times[index] = DateTime.Now;
        RefreshDllPipeline();
    }

    private void SetDllPipelineForGame(GameProject game, int stage, string status, string detail)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SetDllPipelineForGame(game, stage, status, detail)));
            return;
        }
        if (!_dllPipelineStates.TryGetValue(game.Path, out var state))
            _dllPipelineStates[game.Path] = state = new DllPipelineState();
        state.Labels[stage] = status;
        state.Details[stage] = detail;
        state.Times[stage] = DateTime.Now;
        RefreshDllPipeline();
    }

    // Only advance stages from observed output, not button clicks.
    // This is an in-session status display; no stale persisted success is claimed.
    private void UpdateDllPipelineFromLog(string line)
    {
        if (ProjectsGrid == null) return;
        string s = line.Trim();
        if (s.StartsWith("=== Pre-build DLL recovery:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("=== DLL compatibility:", StringComparison.OrdinalIgnoreCase))
        {
            var selected = Selected();
            _dllPipelineActiveProject = selected.Count == 1 ? selected[0].Path : null;
            SetDllPipelineStage(0, "Running", s);
        }
        else if (s.StartsWith("DLL recovery audit:", StringComparison.OrdinalIgnoreCase))
        {
            bool unresolved = !s.Contains("0 unresolved", StringComparison.OrdinalIgnoreCase);
            SetDllPipelineStage(0, unresolved ? "Recommended" : "Complete", s);
            if (!unresolved && s.Contains("0 local recovery candidate", StringComparison.OrdinalIgnoreCase))
                SetDllPipelineStage(1, "Not needed", "No local DLL recovery candidates detected");
        }
        else if (s.Contains("[DLL migration completed]", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(1, "Complete", s);
        else if (s.Contains("[DLL migration failed]", StringComparison.OrdinalIgnoreCase) ||
                 s.Contains("[DLL migration error]", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(1, "Failed", s);
        else if (s.StartsWith("> dotnet build ", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("> dotnet publish ", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(2, "Running", s);
        else if (s.Equals("Build succeeded.", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(2, "Complete", s);
        else if (s.Equals("Build FAILED.", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(2, "Failed", s);
        else if (s.Contains("Build Manager deployed and verified:", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(3, "Complete", s);
        else if (s.Contains("XNA dependency installation completed", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(3, "Complete", s);
        else if (s.StartsWith("=== Running ", StringComparison.OrdinalIgnoreCase))
        {
            var selected = Selected();
            _dllPipelineActiveProject = selected.Count == 1 ? selected[0].Path : null;
            SetDllPipelineStage(4, "Running", s);
        }
        else if (s.Contains("MOJOSHADER_compileEffect Error", StringComparison.OrdinalIgnoreCase) ||
                 s.Contains("[FNA EffectReader] FAILED:", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(4, "Shader error", s);
        else if (s.Contains("Game exited normally (exit 0)", StringComparison.OrdinalIgnoreCase))
            SetDllPipelineStage(4, "Exited normally", s);
        else if (s.Contains("Exited with code ", StringComparison.OrdinalIgnoreCase))
        {
            if (_dllPipelineActiveProject != null &&
                _dllPipelineStates.TryGetValue(_dllPipelineActiveProject, out var state) &&
                state.Labels[4] != "Shader error")
                SetDllPipelineStage(4, "Crashed", s);
        }
    }
}
