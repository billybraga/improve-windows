using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;

namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// Tells which apps stream from the camera, from the same Media Foundation reports as the Windows camera privacy indicator.
/// (The CapabilityAccessManager registry isn't kept up to date on every machine.)
/// </summary>
[ComVisible(true)]
internal sealed class CameraActivity : IMFSensorActivitiesReportCallback, IDisposable
{
    private readonly string _nameMatch;
    private readonly uint _selfProcessId = (uint) Environment.ProcessId;
    private IMFSensorActivityMonitor? _monitor;
    private volatile IReadOnlyList<uint> _streamingProcessIds = [];

    public CameraActivity(string nameMatch)
    {
        _nameMatch = nameMatch;

        // Reference counted: balanced by MFShutdown in Dispose
        PInvoke.MFStartup(PInvoke.MF_VERSION, PInvoke.MFSTARTUP_FULL).ThrowOnFailure();
        PInvoke.MFCreateSensorActivityMonitor(this, out var monitor).ThrowOnFailure();
        _monitor = monitor;
        _monitor.Start();
    }

    /// <summary>
    /// Whether another app than this one streams from the camera.
    /// </summary>
    public bool IsUsedByOtherApp => _streamingProcessIds.Any(x => x != _selfProcessId);

    public IReadOnlyList<uint> StreamingProcessIds => _streamingProcessIds;

    public unsafe void OnActivitiesReport(IMFSensorActivitiesReport sensorActivitiesReport)
    {
        var streaming = new List<uint>();

        Span<char> name = stackalloc char[256];

        sensorActivitiesReport.GetCount(out var count);
        for (uint i = 0; i < count; i++)
        {
            sensorActivitiesReport.GetActivityReport(i, out var report);

            name.Clear();
            report.GetFriendlyName(name, out var written);
            var friendlyName = name[..(int) Math.Min(written, (uint) name.Length)].ToString().TrimEnd('\0');
            if (!friendlyName.Contains(_nameMatch, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            report.GetProcessCount(out var processCount);
            for (uint p = 0; p < processCount; p++)
            {
                report.GetProcessActivity(p, out var process);
                BOOL isStreaming;
                process.GetStreamingState(&isStreaming);
                process.GetProcessId(out var processId);
                if (isStreaming)
                {
                    streaming.Add(processId);
                }
            }
        }

        _streamingProcessIds = streaming;
    }

    public void Dispose()
    {
        if (_monitor is not null)
        {
            _monitor.Stop();
            _ = Marshal.ReleaseComObject(_monitor);
            _monitor = null;
            _ = PInvoke.MFShutdown();
        }
    }
}
