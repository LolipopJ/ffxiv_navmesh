using Dalamud.Game.Config;
using System;

namespace Navmesh.Movement;

internal sealed class MountedTakeoff
{
	private const UiControlOption Option = UiControlOption.FlyingControlType;
	private uint? _original;
	private uint _pad;
	private bool _released;
	private bool _restorePending;

	// UiControl refers to the currently active keyboard or gamepad configuration.
	internal bool AllowJump(bool temporary, bool fieldOperation)
	{
		// Field operations prohibit flight even when single-jump takeoff is selected.
		if (fieldOperation)
			return true;
		if (_released || _restorePending)
			return false;
		var config = Service.GameConfig;
		if (!config.TryGet(Option, out UIntConfigProperties? limits) || limits is not { Minimum: 0, Maximum: 1, Default: <= 1 } ||
			!config.TryGet(UiConfigOption.PadMode, out uint pad) || !config.TryGet(Option, out uint current))
			return false;

		// The game's default is single-jump takeoff. Only accept the other binary value.
		if (_original != null && pad != _pad)
			return false;
		if (current == 1u - limits.Default)
			return true;
		if (!temporary || current != limits.Default || _original != null)
			return false;

		_original = current;
		_pad = pad;
		try
		{
			config.Set(Option, 1u - current);
			if (config.TryGet(Option, out uint actual) && actual == 1u - current)
				return true;
			Restore();
			return false;
		}
		catch (Exception ex)
		{
			Service.Log.Warning(ex, "Unable to switch mount takeoff mode");
			_released = true;
			Restore();
			return false;
		}
	}

	internal void Update(bool keep)
	{
		if (_original == null)
			return;
		if (!keep || _restorePending)
		{
			Restore();
			return;
		}
		var config = Service.GameConfig;
		if (config.TryGet(UiConfigOption.PadMode, out uint pad) && pad == _pad &&
			config.TryGet(Option, out uint current) && current == _original)
		{
			// The player changed the setting. Do not reclaim it during this task.
			_original = null;
			_released = true;
		}
	}

	internal void End()
	{
		Restore();
		_released = false;
	}

	private void Restore()
	{
		if (_original is not uint original)
			return;
		_restorePending = true;
		var config = Service.GameConfig;
		if (!config.TryGet(UiConfigOption.PadMode, out uint pad) || pad != _pad || !config.TryGet(Option, out uint current))
			return;
		try
		{
			if (current == 1u - original)
			{
				config.Set(Option, original);
				if (!config.TryGet(Option, out uint actual) || actual != original)
					return;
			}
			_original = null;
			_restorePending = false;
		}
		catch (Exception ex)
		{
			Service.Log.Warning(ex, "Unable to restore mount takeoff mode");
		}
	}
}
