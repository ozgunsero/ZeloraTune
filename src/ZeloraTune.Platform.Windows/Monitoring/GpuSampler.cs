// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using ZeloraTune.Platform.Windows.Interop;

namespace ZeloraTune.Platform.Windows.Monitoring;

/// <summary>
/// GPU load the way Task Manager reports it: the PDH counter <c>\GPU Engine(*)\Utilization Percentage</c> has one
/// instance per process and engine; the shares of one engine are summed over its processes and the busiest engine
/// is the GPU's load. <c>null</c> when the machine exposes no GPU counters.
/// </summary>
internal sealed class GpuSampler : IDisposable
{
    private nint _query;
    private nint _counter;

    public GpuSampler()
    {
        if (NativeMethods.PdhOpenQuery(null, 0, out _query) != NativeMethods.ErrorSuccess)
        {
            _query = 0;
            return;
        }

        if (NativeMethods.PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != NativeMethods.ErrorSuccess)
        {
            Dispose();
            return;
        }

        // Rate counter: the first collection only primes it.
        _ = NativeMethods.PdhCollectQueryData(_query);
    }

    public double? Sample()
    {
        if (_query == 0 || NativeMethods.PdhCollectQueryData(_query) != NativeMethods.ErrorSuccess)
            return null;

        const uint format = NativeMethods.PdhFmtDouble | NativeMethods.PdhFmtNoCap100;
        uint size = 0;
        var status = NativeMethods.PdhGetFormattedCounterArray(_counter, format, ref size, out _, 0);
        if (status != NativeMethods.PdhMoreData || size == 0)
            return status == NativeMethods.ErrorSuccess ? 0 : null;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (NativeMethods.PdhGetFormattedCounterArray(_counter, format, ref size, out var count, buffer) != NativeMethods.ErrorSuccess)
                return null;

            var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var stride = nint.Size + Marshal.SizeOf<NativeMethods.PdhFmtCounterValue>();
            for (var i = 0; i < count; i++)
            {
                var item = buffer + i * stride;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                var value = Marshal.PtrToStructure<NativeMethods.PdhFmtCounterValue>(item + nint.Size);
                if (name is null || value.CStatus != NativeMethods.ErrorSuccess || !double.IsFinite(value.DoubleValue))
                    continue;

                var engine = EngineKey(name);
                engines[engine] = engines.GetValueOrDefault(engine) + value.DoubleValue;
            }

            return engines.Count == 0 ? 0 : Math.Clamp(engines.Values.Max(), 0, 100);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>"pid_1234_luid_0x0_0x1_phys_0_eng_3_engtype_3D" → "luid_0x0_0x1_phys_0_eng_3_engtype_3D".</summary>
    internal static string EngineKey(string instance)
    {
        var at = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        return at > 0 ? instance[at..] : instance;
    }

    public void Dispose()
    {
        if (_query != 0)
            _ = NativeMethods.PdhCloseQuery(_query);
        _query = 0;
        _counter = 0;
    }
}
