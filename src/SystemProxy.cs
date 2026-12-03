using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace AgosClip;

/// <summary>
/// The Windows system proxy, re-read whenever it changes.
///
/// .NET 8's own system proxy (<see cref="HttpClient.DefaultProxy"/>) is read once per process, and if no proxy
/// is set at that moment it stays "no proxy" for good. AgosClip starts with Windows, usually before Clash and
/// similar tools switch their system proxy on, so Google translate and github.com went direct — and timed out
/// in mainland China — until AgosClip was restarted.
///
/// This wrapper rebuilds .NET's own implementation (proxy environment variables, manual proxy, PAC script /
/// auto-detect) whenever the Internet Settings in the registry change, checking at most once a second.
/// </summary>
public sealed class SystemProxy : IWebProxy
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // System.Net.Http.SystemProxyInfo.ConstructSystemProxy() builds a fresh copy of what DefaultProxy holds.
    // It is internal, but the runtime ships with the app (self-contained), so it can't change underneath us;
    // the self-test checks it is still there.
    static readonly Func<IWebProxy>? Construct = FindConstructor();

    public static SystemProxy Instance { get; } = new(ReadSignature, Construct ?? (() => HttpClient.DefaultProxy), checkEveryMs: 1000);

    /// <summary>Changes each time the system proxy changes.</summary>
    public static int Generation => Instance._generation;

    /// <summary>False if this runtime no longer has the internal method: then changes need a restart, as before.</summary>
    internal static bool CanRebuild => Construct != null;

    readonly Func<string> _signature;
    readonly Func<IWebProxy> _build;
    readonly int _checkEveryMs;
    readonly object _lock = new();
    volatile IWebProxy _inner;
    string _sig;
    long _checkedAt;
    int _generation;

    internal SystemProxy(Func<string> signature, Func<IWebProxy> build, int checkEveryMs)
    {
        (_signature, _build, _checkEveryMs) = (signature, build, checkEveryMs);
        _sig = SafeSignature();
        _inner = build();
        _checkedAt = Environment.TickCount64;
    }

    public ICredentials? Credentials { get => _inner.Credentials; set => _inner.Credentials = value; }

    public Uri? GetProxy(Uri destination) => Current.GetProxy(destination);

    public bool IsBypassed(Uri host) => Current.IsBypassed(host);

    IWebProxy Current
    {
        get
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _checkedAt) >= _checkEveryMs) Refresh();
            return _inner;
        }
    }

    /// <summary>Re-reads the settings now; true if they changed.</summary>
    internal bool Refresh()
    {
        lock (_lock)
        {
            Interlocked.Exchange(ref _checkedAt, Environment.TickCount64);
            var sig = SafeSignature();
            if (sig == _sig) return false;
            _sig = sig;
            try { _inner = _build(); }
            catch (Exception ex) { App.Log("network: rebuilding the system proxy failed: " + ex.Message); return false; }
            Interlocked.Increment(ref _generation);
            App.Log("network: system proxy changed → " + Describe(_inner));
            return true;
        }
    }

    static string Describe(IWebProxy p)
    {
        try
        {
            var probe = new Uri("https://translate.googleapis.com/");
            return p.IsBypassed(probe) || p.GetProxy(probe) is not { } u || u == probe ? "direct" : u.Authority;
        }
        catch { return "?"; }
    }

    string SafeSignature()
    {
        try { return _signature(); }
        catch { return _sig ?? ""; }
    }

    /// <summary>Everything WinINet keeps about the current user's proxy (DefaultConnectionSettings holds the authoritative copy).</summary>
    static string ReadSignature()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        if (k == null) return "";
        var sb = new StringBuilder();
        foreach (var name in new[] { "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL", "AutoDetect" })
            sb.Append(k.GetValue(name)).Append('|');
        using var c = k.OpenSubKey("Connections");
        if (c?.GetValue("DefaultConnectionSettings") is byte[] blob) sb.Append(Convert.ToHexString(blob));
        return sb.ToString();
    }

    static Func<IWebProxy>? FindConstructor()
    {
        try
        {
            var m = typeof(HttpClient).Assembly.GetType("System.Net.Http.SystemProxyInfo")
                ?.GetMethod("ConstructSystemProxy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            if (m == null || !typeof(IWebProxy).IsAssignableFrom(m.ReturnType)) return null;
            return m.CreateDelegate<Func<IWebProxy>>();
        }
        catch { return null; }
    }
}
