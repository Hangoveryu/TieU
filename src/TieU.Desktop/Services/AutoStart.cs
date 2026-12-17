using System;
using Microsoft.Win32;

namespace TieU.Desktop.Services;

internal enum StartupState { Off, On, ManagedElsewhere, DisabledByWindows, Unavailable }

internal sealed class AutoStart
{
  private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
  private const string Approval = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
  private const string Name = "TieU";
  private readonly string _command;
  private readonly bool _portable;

  public AutoStart(bool portable)
  {
    _portable = portable;
    _command = "\"" + System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TieU.exe") + "\" --autostart";
  }

  public StartupState Read()
  {
    if (_portable) return StartupState.Unavailable;
    try
    {
      using var key = Registry.CurrentUser.OpenSubKey(Run);
      object? entry = key?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
      if (entry == null) return StartupState.Off;
      if (!Owns(entry, key!.GetValueKind(Name)))
        return StartupState.ManagedElsewhere;
      using var approved = Registry.CurrentUser.OpenSubKey(Approval);
      return approved?.GetValue(Name) is byte[] state && state.Length > 0 && (state[0] == 3 || state[0] == 7)
        ? StartupState.DisabledByWindows : StartupState.On;
    }
    catch (Exception) { return StartupState.Unavailable; }
  }

  public StartupState Set(bool enabled)
  {
    if (_portable) return StartupState.Unavailable;
    using var key = Registry.CurrentUser.CreateSubKey(Run, true);
    object? entry = key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    if (entry != null && !Owns(entry, key.GetValueKind(Name)))
      return StartupState.ManagedElsewhere;
    if (enabled) key.SetValue(Name, _command, RegistryValueKind.String);
    else if (entry != null) key.DeleteValue(Name, false);
    return Read();
  }

  internal bool Owns(object entry, RegistryValueKind kind) =>
    kind == RegistryValueKind.String && string.Equals(entry as string, _command, StringComparison.Ordinal);
}
