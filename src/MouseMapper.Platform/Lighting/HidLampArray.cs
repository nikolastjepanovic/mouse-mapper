using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using MouseMapper.Core.Lighting;

namespace MouseMapper.Platform.Lighting
{
    /// <summary>One lamp as the device describes it.</summary>
    public sealed class LampDescription
    {
        public int Index;
        /// <summary>Position on the device in millimetres.</summary>
        public double X, Y, Z;
        /// <summary>HID lamp purposes bit field: 1 control (keys), 2 accent, 4 branding, 8 status, 16 illumination, 32 presentation.</summary>
        public int Purposes;
        public bool Programmable = true;
        public int RedLevels, GreenLevels, BlueLevels, IntensityLevels;
        public bool FullColor => RedLevels > 1 && GreenLevels > 1 && BlueLevels > 1;
    }

    /// <summary>
    /// A device that follows the HID "Lighting and Illumination" standard (usage page 0x59, LampArray).
    /// Talks to the device directly with HID feature reports, so it also works while another window has the focus.
    /// </summary>
    public sealed class HidLampArray : IDisposable, ILampTarget
    {
        private const ushort Page = 0x59;
        private const ushort UAttributesReport = 0x02, ULampCount = 0x03, UWidth = 0x04, UHeight = 0x05, UDepth = 0x06, UKind = 0x07, UMinInterval = 0x08;
        private const ushort URequestReport = 0x20, ULampId = 0x21, UResponseReport = 0x22, UPosX = 0x23, UPosY = 0x24, UPosZ = 0x25, UPurposes = 0x26;
        private const ushort URedLevels = 0x28, UGreenLevels = 0x29, UBlueLevels = 0x2A, UIntensityLevels = 0x2B, UProgrammable = 0x2C;
        private const ushort UMultiReport = 0x50, URed = 0x51, UGreen = 0x52, UBlue = 0x53, UIntensity = 0x54, UFlags = 0x55;
        private const ushort URangeReport = 0x60, URangeStart = 0x61, URangeEnd = 0x62, UControlReport = 0x70, UAutonomous = 0x71;

        /// <summary>Where a value sits inside a feature report.</summary>
        private struct Field
        {
            public int Offset, Size;   // bytes
            public uint Max;
            public bool Found => Size > 0;
        }

        private struct Cap
        {
            public ushort Usage, LinkUsage, DataIndex, BitSize, ReportCount;
            public byte ReportId;
            public bool IsButton;
            public uint Max;
        }

        private SafeFileHandle _handle;
        private IntPtr _preparsed;
        private int _reportLength;
        private List<Cap> _caps;
        private readonly object _gate = new object();

        private byte _multiId, _rangeId, _controlId;
        private Field _multiCount, _multiFlags, _rangeFlags, _rangeStart, _rangeEnd, _rangeR, _rangeG, _rangeB, _rangeI, _autonomous;
        private Field[] _slotId, _slotR, _slotG, _slotB, _slotI;
        private byte[] _buffer;

        public string Path { get; private set; }
        public string Name { get; private set; }
        /// <summary>Same form as mouse keys: VID_xxxx&amp;PID_xxxx.</summary>
        public string Key { get; private set; }
        public int LampCount { get; private set; }
        /// <summary>1 keyboard, 2 mouse, 3 game controller, 4 peripheral, 5 scene, 6 notification, 7 chassis, 8 wearable, 9 furniture, 10 art.</summary>
        public int Kind { get; private set; }
        /// <summary>Size of the lit area in millimetres.</summary>
        public double Width { get; private set; }
        public double Height { get; private set; }
        public double Depth { get; private set; }
        /// <summary>Shortest time between two updates the device accepts, in milliseconds.</summary>
        public double MinUpdateIntervalMs { get; private set; }
        public IReadOnlyList<LampDescription> Lamps { get; private set; }
        /// <summary>How many lamps one update report carries.</summary>
        public int LampsPerReport => _slotId?.Length ?? 0;
        public int FailedWrites { get; private set; }
        public bool IsKeyboard => Kind == 1;
        public bool FullColor => true;
        bool ILampTarget.ApplyNative(LightingProfile profile) => false;
        /// <summary>The device's lighting reports as Windows parsed them, for the log.</summary>
        public string Layout { get; private set; }

        public string KindName
        {
            get
            {
                switch (Kind)
                {
                    case 1: return "Keyboard";
                    case 2: return "Mouse";
                    case 3: return "Game controller";
                    case 4: return "Peripheral";
                    case 5: return "Scene light";
                    case 6: return "Notification light";
                    case 7: return "PC case";
                    case 8: return "Wearable";
                    case 9: return "Furniture";
                    case 10: return "Art";
                    default: return "Lighting device";
                }
            }
        }

        private HidLampArray() { }

        // ---- discovery -------------------------------------------------------------------------------------

        /// <summary>Device paths of every connected HID collection that is a LampArray.</summary>
        public static List<string> FindPaths() => AllHidPaths().Where(IsLampArray).ToList();

        /// <summary>Device paths of every connected HID collection.</summary>
        internal static List<string> AllHidPaths()
        {
            var result = new List<string>();
            Guid hid;
            HidNative.HidD_GetHidGuid(out hid);
            IntPtr set = HidNative.SetupDiGetClassDevs(ref hid, null, IntPtr.Zero, HidNative.DIGCF_PRESENT | HidNative.DIGCF_DEVICEINTERFACE);
            if (set == HidNative.InvalidHandle) return result;
            try
            {
                var data = new HidNative.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(HidNative.SP_DEVICE_INTERFACE_DATA)) };
                for (uint i = 0; HidNative.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref data); i++)
                {
                    uint needed = 0;
                    HidNative.SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, ref needed, IntPtr.Zero);
                    if (needed == 0) continue;
                    IntPtr detail = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!HidNative.SetupDiGetDeviceInterfaceDetail(set, ref data, detail, needed, ref needed, IntPtr.Zero)) continue;
                        var path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        if (!string.IsNullOrEmpty(path)) result.Add(path);
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { HidNative.SetupDiDestroyDeviceInfoList(set); }
            return result;
        }

        private static bool IsLampArray(string path)
        {
            using (var handle = HidNative.CreateFile(path, 0, HidNative.ShareReadWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) return false;
                IntPtr preparsed;
                if (!HidNative.HidD_GetPreparsedData(handle, out preparsed)) return false;
                try
                {
                    HidNative.HIDP_CAPS caps;
                    return HidNative.HidP_GetCaps(preparsed, out caps) == HidNative.Success && caps.UsagePage == Page && caps.Usage == 1;
                }
                finally { HidNative.HidD_FreePreparsedData(preparsed); }
            }
        }

        /// <summary>Opens the device and reads its lamps. Returns null (with a reason) when that is not possible.</summary>
        public static HidLampArray Open(string path, out string error)
        {
            var device = new HidLampArray { Path = path };
            try
            {
                error = device.Initialize();
                if (error == null) return device;
                if (device.Layout != null) error += " Layout: " + device.Layout;
            }
            catch (Exception ex) { error = ex.Message; }
            device.Dispose();
            return null;
        }

        private string Initialize()
        {
            _handle = HidNative.CreateFile(Path, HidNative.GenericRead | HidNative.GenericWrite, HidNative.ShareReadWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero);
            if (_handle.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                _handle = HidNative.CreateFile(Path, 0, HidNative.ShareReadWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero);
                if (_handle.IsInvalid) return "Windows did not allow opening the device (error " + code + ").";
            }
            if (!HidNative.HidD_GetPreparsedData(_handle, out _preparsed)) return "The device description could not be read.";
            HidNative.HIDP_CAPS caps;
            if (HidNative.HidP_GetCaps(_preparsed, out caps) != HidNative.Success) return "The device description could not be read.";
            _reportLength = caps.FeatureReportByteLength;
            if (_reportLength < 2) return "The device has no lighting reports.";
            _buffer = new byte[_reportLength];
            _caps = ReadCaps(caps);
            Layout = string.Join("; ", _caps.Select(c => "r" + c.ReportId + " u" + c.Usage.ToString("X2") + " in" + c.LinkUsage.ToString("X2") + " " + c.BitSize + "b×" + c.ReportCount + (c.IsButton ? " btn" : string.Empty) + " #" + c.DataIndex));

            var match = Regex.Match(Path, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            Key = match.Success ? ("VID_" + match.Groups[1].Value + "&PID_" + match.Groups[2].Value).ToUpperInvariant() : Path.ToUpperInvariant();
            var text = new byte[512];
            Name = HidNative.HidD_GetProductString(_handle, text, text.Length) ? Encoding.Unicode.GetString(text).Split('\0')[0].Trim() : null;
            if (string.IsNullOrWhiteSpace(Name)) Name = "Lighting device";

            // What the device is and how many lamps it has.
            byte attributesId = ReportOf(UAttributesReport, ULampCount);
            var attributes = GetReport(attributesId);
            if (attributes == null) return "The device did not answer the question about its lamps.";
            LampCount = (int)Read(attributes, One(attributesId, ULampCount));
            Width = Read(attributes, One(attributesId, UWidth)) / 1000.0;
            Height = Read(attributes, One(attributesId, UHeight)) / 1000.0;
            Depth = Read(attributes, One(attributesId, UDepth)) / 1000.0;
            Kind = (int)Read(attributes, One(attributesId, UKind));
            MinUpdateIntervalMs = Read(attributes, One(attributesId, UMinInterval)) / 1000.0;
            if (LampCount <= 0 || LampCount > 4096) return "The device reports no lamps.";

            // How to write colours.
            _multiId = ReportOf(UMultiReport, ULampId);
            _rangeId = ReportOf(URangeReport, URangeStart);
            _controlId = ReportOf(UControlReport, UAutonomous);
            _multiCount = One(_multiId, ULampCount);
            _multiFlags = One(_multiId, UFlags);
            _slotId = All(_multiId, ULampId);
            _slotR = All(_multiId, URed);
            _slotG = All(_multiId, UGreen);
            _slotB = All(_multiId, UBlue);
            _slotI = All(_multiId, UIntensity);
            _rangeFlags = One(_rangeId, UFlags);
            _rangeStart = One(_rangeId, URangeStart);
            _rangeEnd = One(_rangeId, URangeEnd);
            _rangeR = One(_rangeId, URed);
            _rangeG = One(_rangeId, UGreen);
            _rangeB = One(_rangeId, UBlue);
            _rangeI = One(_rangeId, UIntensity);
            _autonomous = One(_controlId, UAutonomous);
            int slots = _slotId.Length;
            if (slots == 0 || _slotR.Length != slots || _slotG.Length != slots || _slotB.Length != slots || !_multiCount.Found)
                return "The device describes its colour reports in a way mouse-mapper does not understand yet. (" + slots + " ids, " + _slotR.Length + "/" + _slotG.Length + "/" + _slotB.Length + " colours, count " + _multiCount.Found + ", " + _reportLength + " bytes)";
            if (_slotI.Length != slots) _slotI = new Field[0];

            // Where every lamp is.
            byte requestId = ReportOf(URequestReport, ULampId), responseId = ReportOf(UResponseReport, ULampId);
            var requestLamp = One(requestId, ULampId);
            Field rId = One(responseId, ULampId), rx = One(responseId, UPosX), ry = One(responseId, UPosY), rz = One(responseId, UPosZ), rp = One(responseId, UPurposes);
            Field rr = One(responseId, URedLevels), rg = One(responseId, UGreenLevels), rb = One(responseId, UBlueLevels), ri = One(responseId, UIntensityLevels), rprog = One(responseId, UProgrammable);
            var lamps = new List<LampDescription>(LampCount);
            bool positions = requestLamp.Found && rx.Found && ry.Found;
            if (positions)
            {
                // The device answers for the requested lamp first and then moves on to the next one by itself.
                Array.Clear(_buffer, 0, _buffer.Length);
                _buffer[0] = requestId;
                Write(_buffer, requestLamp, 0);
                positions = HidNative.HidD_SetFeature(_handle, _buffer, _buffer.Length);
            }
            for (int i = 0; i < LampCount; i++)
            {
                var lamp = new LampDescription { Index = i, RedLevels = 255, GreenLevels = 255, BlueLevels = 255, IntensityLevels = 255 };
                var response = positions ? GetReport(responseId) : null;
                if (response != null)
                {
                    if (rId.Found) lamp.Index = (int)Read(response, rId);
                    lamp.X = Read(response, rx) / 1000.0;
                    lamp.Y = Read(response, ry) / 1000.0;
                    lamp.Z = Read(response, rz) / 1000.0;
                    lamp.Purposes = (int)Read(response, rp);
                    if (rr.Found) lamp.RedLevels = (int)Read(response, rr);
                    if (rg.Found) lamp.GreenLevels = (int)Read(response, rg);
                    if (rb.Found) lamp.BlueLevels = (int)Read(response, rb);
                    if (ri.Found) lamp.IntensityLevels = (int)Read(response, ri);
                    if (rprog.Found) lamp.Programmable = Read(response, rprog) != 0;
                }
                else
                {
                    // No positions: spread the lamps on a line so effects still have something to travel along.
                    lamp.X = LampCount > 1 ? i * Math.Max(Width, 100) / (LampCount - 1) : 0;
                }
                lamps.Add(lamp);
            }
            Lamps = lamps.GroupBy(l => l.Index).Select(g => g.First()).OrderBy(l => l.Index).ToList();
            return null;
        }

        // ---- control -----------------------------------------------------------------------------------------

        /// <summary>false = this app decides the colours; true = hand the lights back to the device's own effect.</summary>
        public bool SetAutonomous(bool autonomous)
        {
            if (!_autonomous.Found) return true;   // devices without the switch simply accept colours
            lock (_gate)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                _buffer[0] = _controlId;
                Write(_buffer, _autonomous, autonomous ? 1u : 0u);
                return Send();
            }
        }

        /// <summary>One colour per lamp, in the order of <see cref="Lamps"/>.</summary>
        public bool Update(Rgb[] colors)
        {
            if (_handle == null || _handle.IsInvalid || colors == null) return false;
            lock (_gate)
            {
                int count = Math.Min(colors.Length, Lamps.Count);
                if (count == 0) return true;
                bool uniform = _rangeStart.Found && _rangeEnd.Found && _rangeR.Found;
                for (int i = 1; uniform && i < count; i++) uniform = colors[i].Equals(colors[0]);
                if (uniform && count == Lamps.Count)
                {
                    Array.Clear(_buffer, 0, _buffer.Length);
                    _buffer[0] = _rangeId;
                    Write(_buffer, _rangeFlags, 1);
                    Write(_buffer, _rangeStart, (uint)Lamps[0].Index);
                    Write(_buffer, _rangeEnd, (uint)Lamps[count - 1].Index);
                    Write(_buffer, _rangeR, colors[0].R);
                    Write(_buffer, _rangeG, colors[0].G);
                    Write(_buffer, _rangeB, colors[0].B);
                    Write(_buffer, _rangeI, _rangeI.Max == 0 ? 255 : _rangeI.Max);
                    return Send();
                }

                int slots = _slotId.Length;
                for (int start = 0; start < count; start += slots)
                {
                    int n = Math.Min(slots, count - start);
                    Array.Clear(_buffer, 0, _buffer.Length);
                    _buffer[0] = _multiId;
                    Write(_buffer, _multiCount, (uint)n);
                    Write(_buffer, _multiFlags, start + n >= count ? 1u : 0u);   // 1 = last report of this frame: show it
                    for (int s = 0; s < n; s++)
                    {
                        var color = colors[start + s];
                        Write(_buffer, _slotId[s], (uint)Lamps[start + s].Index);
                        Write(_buffer, _slotR[s], color.R);
                        Write(_buffer, _slotG[s], color.G);
                        Write(_buffer, _slotB[s], color.B);
                        if (_slotI.Length > 0) Write(_buffer, _slotI[s], _slotI[s].Max == 0 ? 255 : _slotI[s].Max);
                    }
                    if (!Send()) return false;
                }
                return true;
            }
        }

        private bool Send()
        {
            if (HidNative.HidD_SetFeature(_handle, _buffer, _buffer.Length)) return true;
            FailedWrites++;
            return false;
        }

        private byte[] GetReport(byte reportId)
        {
            var buffer = new byte[_reportLength];
            buffer[0] = reportId;
            return HidNative.HidD_GetFeature(_handle, buffer, buffer.Length) ? buffer : null;
        }

        // ---- report layout --------------------------------------------------------------------------------------

        private List<Cap> ReadCaps(HidNative.HIDP_CAPS caps)
        {
            var list = new List<Cap>();
            ushort n = caps.NumberFeatureValueCaps;
            if (n > 0)
            {
                var values = new HidNative.HIDP_VALUE_CAPS[n];
                if (HidNative.HidP_GetValueCaps(HidNative.Feature, values, ref n, _preparsed) == HidNative.Success)
                    for (int i = 0; i < n; i++)
                    {
                        var v = values[i];
                        if (v.UsagePage != Page) continue;
                        int span = v.IsRange != 0 ? v.UsageMax - v.UsageMin : 0;
                        for (int k = 0; k <= span; k++)
                            list.Add(new Cap
                            {
                                Usage = (ushort)(v.UsageMin + k), LinkUsage = v.LinkUsage, ReportId = v.ReportID, DataIndex = (ushort)(v.DataIndexMin + k),
                                BitSize = v.BitSize, ReportCount = v.IsRange != 0 ? (ushort)1 : v.ReportCount, Max = unchecked((uint)v.LogicalMax)
                            });
                    }
            }
            n = caps.NumberFeatureButtonCaps;
            if (n > 0)
            {
                var buttons = new HidNative.HIDP_BUTTON_CAPS[n];
                if (HidNative.HidP_GetButtonCaps(HidNative.Feature, buttons, ref n, _preparsed) == HidNative.Success)
                    for (int i = 0; i < n; i++)
                    {
                        var b = buttons[i];
                        if (b.UsagePage != Page) continue;
                        int span = b.IsRange != 0 ? b.UsageMax - b.UsageMin : 0;
                        for (int k = 0; k <= span; k++)
                            list.Add(new Cap { Usage = (ushort)(b.UsageMin + k), LinkUsage = b.LinkUsage, ReportId = b.ReportID, DataIndex = (ushort)(b.DataIndexMin + k), BitSize = 1, ReportCount = 1, IsButton = true, Max = 1 });
                    }
            }
            return list.OrderBy(c => c.DataIndex).ToList();
        }

        /// <summary>The report id of the report whose collection has the given usage (falls back to any report carrying the marker usage).</summary>
        private byte ReportOf(ushort collectionUsage, ushort markerUsage)
        {
            foreach (var cap in _caps) if (cap.LinkUsage == collectionUsage && cap.Usage == markerUsage) return cap.ReportId;
            foreach (var cap in _caps) if (cap.LinkUsage == collectionUsage) return cap.ReportId;
            return 0;
        }

        private Field One(byte reportId, ushort usage)
        {
            var all = All(reportId, usage);
            return all.Length > 0 ? all[0] : default(Field);
        }

        /// <summary>Every place the usage appears in the report, in report order.</summary>
        private Field[] All(byte reportId, ushort usage)
        {
            var fields = new List<Field>();
            if (reportId == 0 && _caps.Any(c => c.ReportId != 0)) return fields.ToArray();
            foreach (var cap in _caps)
            {
                if (cap.ReportId != reportId || cap.Usage != usage) continue;
                var first = Locate(cap);
                if (!first.Found && cap.ReportCount > 1) first = LocateByGap(cap);
                if (!first.Found) continue;
                int elementBytes = cap.ReportCount > 1 ? first.Size / cap.ReportCount : first.Size;
                if (elementBytes <= 0) continue;
                for (int i = 0; i < Math.Max(1, (int)cap.ReportCount); i++)
                    fields.Add(new Field { Offset = first.Offset + i * elementBytes, Size = Math.Min(4, elementBytes), Max = cap.Max });
            }
            // Windows numbers the values of one report item backwards, so order them by where they really are.
            return fields.OrderBy(f => f.Offset).ToArray();
        }

        /// <summary>A list of values Windows would not write for us: it is the one stretch of the report no other value uses.</summary>
        private Field LocateByGap(Cap array)
        {
            int bytes = array.BitSize * array.ReportCount / 8;
            if (bytes <= 0 || array.BitSize % 8 != 0) return default(Field);
            var used = new bool[_reportLength];
            used[0] = true;
            foreach (var cap in _caps)
            {
                if (cap.ReportId != array.ReportId || cap.ReportCount > 1) continue;
                var f = Locate(cap);
                for (int i = 0; f.Found && i < f.Size; i++) used[f.Offset + i] = true;
            }
            for (int start = 1; start + bytes <= _reportLength; start++)
            {
                if (used[start] || !used[start - 1]) continue;
                int run = 0;
                while (start + run < _reportLength && !used[start + run]) run++;
                if (run == bytes) return new Field { Offset = start, Size = bytes, Max = array.Max };
            }
            return default(Field);
        }

        /// <summary>Finds the bytes of a value by letting Windows write all ones into an empty report and looking where they landed.</summary>
        private Field Locate(Cap cap)
        {
            var probe = new byte[_reportLength];
            if (HidNative.HidP_InitializeReportForID(HidNative.Feature, cap.ReportId, _preparsed, probe, probe.Length) != HidNative.Success)
            {
                Array.Clear(probe, 0, probe.Length);
                probe[0] = cap.ReportId;
            }
            int status;
            if (cap.ReportCount > 1)
            {
                var ones = new byte[(cap.BitSize * cap.ReportCount + 7) / 8];
                for (int i = 0; i < ones.Length; i++) ones[i] = 0xFF;
                status = HidNative.HidP_SetUsageValueArray(HidNative.Feature, Page, 0, cap.Usage, ones, (ushort)ones.Length, _preparsed, probe, probe.Length);
            }
            else
            {
                var data = new[] { new HidNative.HIDP_DATA { DataIndex = cap.DataIndex, RawValue = cap.BitSize >= 32 ? uint.MaxValue : (1u << cap.BitSize) - 1 } };
                int length = 1;
                status = HidNative.HidP_SetData(HidNative.Feature, data, ref length, _preparsed, probe, probe.Length);
            }
            if (status != HidNative.Success) return default(Field);
            int firstByte = -1, lastByte = -1;
            for (int i = 1; i < probe.Length; i++)
                if (probe[i] != 0) { if (firstByte < 0) firstByte = i; lastByte = i; }
            if (firstByte < 0) return default(Field);
            // Values smaller than a byte (flags) share their byte with padding: they are written as a whole byte.
            return new Field { Offset = firstByte, Size = lastByte - firstByte + 1, Max = cap.Max };
        }

        private static uint Read(byte[] report, Field field)
        {
            if (!field.Found || field.Offset + field.Size > report.Length) return 0;
            uint value = 0;
            for (int i = 0; i < field.Size && i < 4; i++) value |= (uint)report[field.Offset + i] << (8 * i);
            return value;
        }

        private static void Write(byte[] report, Field field, uint value)
        {
            if (!field.Found || field.Offset + field.Size > report.Length) return;
            if (field.Max != 0 && field.Max != uint.MaxValue && value > field.Max && (int)field.Max > 0) value = field.Max;
            for (int i = 0; i < field.Size && i < 4; i++) report[field.Offset + i] = (byte)(value >> (8 * i));
        }

        public string Describe() =>
            Name + " [" + Key + "] " + KindName + ", " + LampCount + " lamps, " + Math.Round(Width) + "×" + Math.Round(Height) + " mm, " +
            LampsPerReport + " lamps per report, reports multi=" + _multiId + " range=" + _rangeId + " control=" + _controlId + ", " + _reportLength + " bytes";

        public void Dispose()
        {
            lock (_gate)
            {
                if (_preparsed != IntPtr.Zero) { HidNative.HidD_FreePreparsedData(_preparsed); _preparsed = IntPtr.Zero; }
                _handle?.Dispose();
                _handle = null;
            }
        }
    }

    internal static class HidNative
    {
        public const int Success = 0x00110000;
        public const int Feature = 2;
        public const uint Overlapped = 0x40000000;
        public const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareReadWrite = 3, OpenExisting = 3;
        public const uint DIGCF_PRESENT = 2, DIGCF_DEVICEINTERFACE = 0x10;
        public static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
            public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID, IsAlias;
            public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
            public byte IsRange, IsStringRange, IsDesignatorRange, IsAbsolute, HasNull, Reserved;
            public ushort BitSize, ReportCount, R1, R2, R3, R4, R5;
            public uint UnitsExp, Units;
            public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
            public ushort UsageMin, UsageMax, StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HIDP_BUTTON_CAPS
        {
            public ushort UsagePage;
            public byte ReportID, IsAlias;
            public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
            public byte IsRange, IsStringRange, IsDesignatorRange, IsAbsolute;
            public ushort ReportCount, R0;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 9)] public uint[] Reserved;
            public ushort UsageMin, UsageMax, StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_DATA
        {
            public ushort DataIndex, Reserved;
            public uint RawValue;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("hid.dll")] public static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsed);
        [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] public static extern bool HidD_FreePreparsedData(IntPtr preparsed);
        [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool HidD_GetFeature(SafeFileHandle device, byte[] buffer, int length);
        [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool HidD_SetFeature(SafeFileHandle device, byte[] buffer, int length);
        [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool HidD_GetProductString(SafeFileHandle device, byte[] buffer, int length);
        [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);
        [DllImport("hid.dll")] public static extern int HidP_GetValueCaps(int reportType, [In, Out] HIDP_VALUE_CAPS[] caps, ref ushort length, IntPtr preparsed);
        [DllImport("hid.dll")] public static extern int HidP_GetButtonCaps(int reportType, [In, Out] HIDP_BUTTON_CAPS[] caps, ref ushort length, IntPtr preparsed);
        [DllImport("hid.dll")] public static extern int HidP_InitializeReportForID(int reportType, byte reportId, IntPtr preparsed, byte[] report, int length);
        [DllImport("hid.dll")] public static extern int HidP_SetData(int reportType, [In, Out] HIDP_DATA[] data, ref int length, IntPtr preparsed, byte[] report, int reportLength);
        [DllImport("hid.dll")] public static extern int HidP_SetUsageValueArray(int reportType, ushort usagePage, ushort linkCollection, ushort usage, byte[] value, ushort valueLength, IntPtr preparsed, byte[] report, int reportLength);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr deviceInfo, ref Guid interfaceClass, uint index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, ref uint required, IntPtr deviceInfo);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    }
}
