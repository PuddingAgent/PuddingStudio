using System.Runtime.InteropServices;
using System.Text;
using PuddingCode.Tools;

namespace PuddingEverything.Windows;

public sealed class EverythingSdk : IEverythingSdk
{
    private const uint EverythingErrorOk = 0;
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    public bool IsAvailable(out string? error)
    {
        error = null;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            error = "Everything provider unavailable: Everything64.dll is supported only on Windows.";
            return false;
        }

        if (!Environment.Is64BitProcess)
        {
            error = "Everything provider unavailable: Pudding must run as a 64-bit process to load Everything64.dll.";
            return false;
        }

        if (!NativeLibrary.TryLoad("Everything64.dll", out var handle))
        {
            error = "Everything provider unavailable: Everything64.dll was not found or could not be loaded. Ensure Everything64.dll is present in the application output directory, or use provider BuiltInRecursiveFileSearch.";
            return false;
        }

        NativeLibrary.Free(handle);
        return true;
    }

    public async Task<EverythingQueryResult> QueryAsync(EverythingQueryRequest request, CancellationToken ct)
    {
        await s_gate.WaitAsync(ct);
        try
        {
            Everything_Reset();
            Everything_SetSearchW(BuildSearchText(request));
            Everything_SetMatchPath(true);
            Everything_SetMatchCase(false);
            Everything_SetRegex(false);
            Everything_SetMax((uint)Math.Clamp(request.MaxResults, 1, EverythingQueryRequest.MaxResultsCeiling));

            if (!Everything_QueryW(true))
                throw CreateQueryException();

            var count = Everything_GetNumResults();
            var items = new List<EverythingQueryItem>((int)Math.Min(count, (uint)request.MaxResults));
            for (uint i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var buffer = new StringBuilder(32768);
                var length = Everything_GetResultFullPathNameW(i, buffer, (uint)buffer.Capacity);
                if (length > 0)
                    items.Add(new EverythingQueryItem(buffer.ToString()));
            }

            return new EverythingQueryResult(items);
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException("Everything provider unavailable: Everything64.dll was not found or could not be loaded. Use provider BuiltInRecursiveFileSearch.", ex);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException("Everything provider unavailable: Everything64.dll could not be loaded by this process. Use provider BuiltInRecursiveFileSearch.", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException("Everything provider unavailable: Everything64.dll does not expose the expected SDK entry points. Use provider BuiltInRecursiveFileSearch.", ex);
        }
        finally
        {
            try
            {
                Everything_Reset();
            }
            finally
            {
                s_gate.Release();
            }
        }
    }

    private static string BuildSearchText(EverythingQueryRequest request)
    {
        var directory = Path.GetFullPath(request.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pattern = string.IsNullOrWhiteSpace(request.Pattern) ? "*" : request.Pattern.Trim();
        return $"\"{directory}\" {pattern}";
    }

    private static InvalidOperationException CreateQueryException()
    {
        var lastError = Everything_GetLastError();
        var message = lastError == EverythingErrorOk
            ? "Everything provider query failed: Everything returned no success signal."
            : $"Everything provider query failed: Everything appears unavailable or not running. LastError={lastError}.";
        return new InvalidOperationException(message + " Use action=list to inspect providers or retry with BuiltInRecursiveFileSearch.");
    }

    [DllImport("Everything64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall)]
    private static extern bool Everything_SetSearchW(string lpSearchString);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void Everything_SetMatchPath(bool bEnable);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void Everything_SetMatchCase(bool bEnable);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void Everything_SetRegex(bool bEnable);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void Everything_SetMax(uint dwMax);

    [DllImport("Everything64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall)]
    private static extern bool Everything_QueryW(bool bWait);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint Everything_GetNumResults();

    [DllImport("Everything64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall)]
    private static extern uint Everything_GetResultFullPathNameW(uint nIndex, StringBuilder lpString, uint nMaxCount);

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint Everything_GetLastError();

    [DllImport("Everything64.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void Everything_Reset();
}
