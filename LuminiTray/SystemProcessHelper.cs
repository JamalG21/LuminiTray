using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace LuminiTray;

/// <summary>
/// Cria instâncias seguras de ProcessStartInfo para utilitários nativos do Windows (System32),
/// definindo WorkingDirectory = System32 para evitar falhas de "Acesso negado" quando o executável
/// do Lumini Tray está em pastas protegidas (ex.: Área de Trabalho, Downloads ou OneDrive).
/// </summary>
public static class SystemProcessHelper
{
    public static string ResolveSystemToolPath(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
            return exeName;

        if (Path.IsPathRooted(exeName))
            return exeName;

        try
        {
            string sysPath = Path.Combine(Environment.SystemDirectory, exeName);
            if (File.Exists(sysPath))
                return sysPath;
        }
        catch { }

        return exeName;
    }

    public static bool IsProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static ProcessStartInfo CreateSystemToolStartInfo(
        string exeName,
        string arguments = "",
        bool elevated = false,
        bool redirectOutput = true,
        string? workingDirectory = null)
    {
        string safeWorkDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.SystemDirectory;

        string fileName = ResolveSystemToolPath(exeName);
        bool needsRunAs = elevated && !IsProcessElevated();

        if (needsRunAs)
        {
            return new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = safeWorkDir,
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
        }

        return new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = safeWorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = redirectOutput
        };
    }
}
