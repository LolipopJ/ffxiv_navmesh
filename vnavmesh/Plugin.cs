using Dalamud.Common;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Navmesh.Localization;
using Navmesh.Movement;
using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Reflection;

namespace Navmesh;

public sealed class Plugin : IDalamudPlugin
{
    private WindowSystem WindowSystem = new("vnavmesh");
    private NavmeshManager _navmeshManager;
    private FollowPath _followPath;
    private AsyncMoveRequest _asyncMove;
    private DTRProvider _dtrProvider;
    private MainWindow _wndMain;
    private IPCProvider _ipcProvider;

    public Plugin(IDalamudPluginInterface dalamud)
    {
        if (!dalamud.ConfigDirectory.Exists)
            dalamud.ConfigDirectory.Create();
        var dalamudRoot = dalamud.GetType().Assembly.
                GetType("Dalamud.Service`1", true)!.MakeGenericType(dalamud.GetType().Assembly.GetType("Dalamud.Dalamud", true)!).
                GetMethod("Get")!.Invoke(null, BindingFlags.Default, null, Array.Empty<object>(), null);
        var dalamudStartInfo = (DalamudStartInfo)dalamudRoot?.GetType().GetProperty("StartInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(dalamudRoot)!;
        InteropGenerator.Runtime.Resolver.GetInstance.Setup(0, dalamudStartInfo.GameVersion?.ToString() ?? "", new(Path.Combine(dalamud.ConfigDirectory.FullName, "cs.json")));
        FFXIVClientStructs.Interop.Generated.Addresses.Register();
        InteropGenerator.Runtime.Resolver.GetInstance.Resolve();

        dalamud.Create<Service>();
        Service.Config.Load(dalamud.ConfigFile);
        Service.Config.Modified += () => Service.Config.Save(dalamud.ConfigFile);
        Loc.Apply(Service.Config.Language, dalamud.UiLanguage);
        dalamud.LanguageChanged += OnDalamudLanguageChanged;
        Loc.LanguageChanged += OnLocLanguageChanged;

        _navmeshManager = new(new($"{dalamud.ConfigDirectory.FullName}/meshcache"));
        _followPath = new(dalamud, _navmeshManager);
        _asyncMove = new(_navmeshManager, _followPath);
        _dtrProvider = new(_navmeshManager, _asyncMove, _followPath);
        _wndMain = new(_navmeshManager, _followPath, _asyncMove, _dtrProvider, dalamud.ConfigDirectory.FullName) { IsOpen = dalamud.IsDev };
        _ipcProvider = new(_navmeshManager, _followPath, _asyncMove, _wndMain, _dtrProvider);

        WindowSystem.AddWindow(_wndMain);
        //_wndMain.IsOpen = true;

        dalamud.UiBuilder.Draw += Draw;
        dalamud.UiBuilder.OpenConfigUi += () => _wndMain.IsOpen = true;

        RegisterCommands();

        Service.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Service.Framework.Update -= OnUpdate;

        Loc.LanguageChanged -= OnLocLanguageChanged;
        Service.PluginInterface.LanguageChanged -= OnDalamudLanguageChanged;

        Service.CommandManager.RemoveHandler("/vnav");
        Service.CommandManager.RemoveHandler("/vnavmesh");
        Service.PluginInterface.UiBuilder.Draw -= Draw;
        WindowSystem.RemoveAllWindows();

        _ipcProvider.Dispose();
        _wndMain.Dispose();
        _dtrProvider.Dispose();
        _asyncMove.Dispose();
        _followPath.Dispose();
        _navmeshManager.Dispose();
    }

    private void RegisterCommands()
    {
        Service.CommandManager.RemoveHandler("/vnav");
        Service.CommandManager.RemoveHandler("/vnavmesh");

        var helpMessage = Loc.T("cmd.help");
        Service.CommandManager.AddHandler("/vnav", new CommandInfo(OnCommand)
        {
            HelpMessage = helpMessage,
            ShowInHelp = true,
        });
        Service.CommandManager.AddHandler("/vnavmesh", new CommandInfo(OnCommand)
        {
            HelpMessage = helpMessage,
            ShowInHelp = false,
        }); // legacy
    }

    private void OnDalamudLanguageChanged(string langCode)
    {
        if (Service.Config.Language == Loc.Auto)
            Loc.Apply(Service.Config.Language, langCode);
    }

    private void OnLocLanguageChanged()
    {
        RegisterCommands();
    }

    public static void DuoLog(Exception ex)
    {
        DuoLog(ex, ex.Message);
        throw ex;
    }

    public static void DuoLog(Exception ex, string message)
    {
        Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {message}");
        Service.Log.Error(ex, message);
    }

    private void OnUpdate(IFramework fwk)
    {
        _navmeshManager.Update();
        _followPath.Update(fwk);
        _asyncMove.Update();
        _dtrProvider.Update();
    }

    private void Draw()
    {
        _wndMain.StartFrame();
        WindowSystem.Draw();
        _wndMain.EndFrame();
    }

    private void OnCommand(string command, string arguments)
    {
        Service.Log.Debug($"cmd: '{command}', args: '{arguments}'");
        var args = arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0)
        {
            _wndMain.IsOpen ^= true;
            return;
        }

        switch (args[0])
        {
            case "reload":
                _navmeshManager.Reload(true);
                break;
            case "rebuild":
                _navmeshManager.Reload(false);
                break;
            case "rebuildall":
                _navmeshManager.ClearAllCacheAndRebuild();
                break;
            case "cancel":
                _navmeshManager.CancelBuild();
                break;
            case "moveto":
                MoveToCommand(args, false, false);
                break;
            case "movedir":
                MoveToCommand(args, true, false);
                break;
            case "movetarget":
                var moveTarget = Service.TargetManager.Target;
                if (moveTarget != null)
                    _asyncMove.MoveTo(moveTarget.Position, false);
                break;
            case "moveflag":
                MoveFlagCommand(false);
                break;
            case "flyto":
                MoveToCommand(args, false, true);
                break;
            case "flydir":
                MoveToCommand(args, true, true);
                break;
            case "flytarget":
                var flyTarget = Service.TargetManager.Target;
                if (flyTarget != null)
                    _asyncMove.MoveTo(flyTarget.Position, true);
                break;
            case "flyflag":
                MoveFlagCommand(true);
                break;
            case "stop":
                _followPath.Stop();
                //_navmeshManager.CancelAllQueries();
                break;
            case "aligncamera":
                if (args.Length == 1)
                    Service.Config.AlignCameraToMovement ^= true;
                else
                    AlignCameraCommand(args[1]);
                Service.Config.NotifyModified();
                break;
            case "dtr":
                Service.Config.EnableDTR ^= true;
                Service.Config.NotifyModified();
                break;
            case "collider":
                Service.Config.ForceShowGameCollision ^= true;
                Service.Config.NotifyModified();
                break;
        }
    }

    private void MoveToCommand(string[] args, bool relativeToPlayer, bool fly)
    {
        static bool TryCoordinate(string arg, out float value) =>
            float.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

        if (args.Length != 4 || !TryCoordinate(args[1], out var x) || !TryCoordinate(args[2], out var y) || !TryCoordinate(args[3], out var z))
        {
            Service.ChatGui.Print(Loc.Format("cmd.coordinates.usage", args[0]));
            return;
        }

        var destination = new Vector3(x, y, z);
        if (relativeToPlayer)
        {
            if (Service.ObjectTable.LocalPlayer is not { } player)
                return;
            destination = player.Position + Vector3.Transform(destination, Matrix4x4.CreateRotationY(player.Rotation));
        }
        _asyncMove.MoveTo(destination, fly);
    }

    private void MoveFlagCommand(bool fly)
    {
        if (_navmeshManager.Query == null)
            return;
        var pt = MapUtils.FlagToPoint(_navmeshManager.Query);
        if (pt == null)
            return;
        _asyncMove.MoveTo(pt.Value, fly);
    }

    private void AlignCameraCommand(string arg)
    {
        arg = arg.ToLower();
        if (arg == "true" || arg == "yes" || arg == "enable")
            Service.Config.AlignCameraToMovement = true;
        else if (arg == "false" || arg == "no" || arg == "disable")
            Service.Config.AlignCameraToMovement = false;
        return;
    }
}
