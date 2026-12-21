// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Avalonia.Data.Converters;

namespace ZeloraTune.App.ViewModels.DiskDoctor;

public static class DiskDoctorConverters
{
    /// <summary>A whole number of bytes as "256 MB", "1 GB", "4 GB" (speed test sizes).</summary>
    public static readonly IValueConverter Bytes = new FuncValueConverter<long, string>(bytes =>
        bytes >= 1L << 30
            ? string.Create(CultureInfo.CurrentCulture, $"{bytes / (double)(1L << 30):0.#} GB")
            : string.Create(CultureInfo.CurrentCulture, $"{bytes / (double)(1L << 20):0} MB"));
}
