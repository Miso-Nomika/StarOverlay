using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StarOverlay.Game.Ingame;

/// <summary>Whether the program that started a process still runs.</summary>
public static class ProcessOwner
{
    /// <summary>True only when the process that started it is known to be gone (when that cannot be told: false, it is left alone).</summary>
    public static bool IsGone(Process process)
    {
        try
        {
            var id = ParentId(process);
            if (id <= 0) return false;
            Process parent;
            try
            {
                parent = Process.GetProcessById(id);
            }
            catch (ArgumentException)
            {
                return true; // no process with this id
            }

            using (parent) return parent.HasExited || parent.StartTime > process.StartTime; // younger than its child: the id was given to another program
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The id of the process that started it (it stays the same after that one ended), 0 = unknown.</summary>
    public static int ParentId(Process process)
    {
        var info = default(BasicInformation);
        return NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<BasicInformation>(), out _) == 0 ? (int)info.Parent : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public nint ExitStatus, Peb, Affinity, Priority, Id, Parent;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int kind, ref BasicInformation info, int size, out int written);
}
