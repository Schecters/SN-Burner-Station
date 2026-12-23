using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Board_Burner
{
    /// <summary>
    /// คำสั่งของ board (ได้จากการดักโปรแกรมเดิม 2026-11-16 — ดู CLAUDE.md)
    /// </summary>
    public sealed class BoardOperations
    {
        /// <summary>ค่าเริ่มต้นของช่วงที่ล้าง = 17 คำสั่ง ตามลำดับเดียวกับโปรแกรมเดิม (หลังแบ่งชุดละ 50)</summary>
        public const string DefaultClearRanges = "0-31,100-114,64,65,66,67,68,150-649";

        /// <summary>โปรแกรมเดิมส่งไม่เกิน 50 register ต่อคำสั่ง → ช่วงที่ยาวกว่านี้แบ่งเป็นหลายคำสั่ง</summary>
        public const int MaxRegistersPerFrame = 50;

        private readonly BoardRtuClient rtu;
        private readonly Func<AppSettings> settings;

        public BoardOperations(BoardRtuClient rtu, Func<AppSettings> settings)
        {
            this.rtu = rtu;
            this.settings = settings;
        }

        /// <summary>ใช้ค่าตั้งล่าสุด (slave / timeout / retry) และเปิด COM port ถ้ายังไม่เปิด</summary>
        public void EnsureOpen()
        {
            AppSettings s = settings();
            rtu.SlaveId = (byte)s.BoardSlaveId;
            rtu.TimeoutMs = s.BoardTimeoutMs;
            rtu.Retries = s.BoardRetries;
            if (rtu.IsOpen && string.Equals(rtu.PortName, s.ComPort, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                rtu.Open(s.ComPort, s.BaudRate, s.Parity, s.DataBits, s.StopBits);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"เปิด {s.ComPort} ไม่ได้ (ถูกโปรแกรมอื่นใช้อยู่ / ไม่มีพอร์ตนี้): {ex.Message}", ex);
            }
        }

        /// <summary>อ่าน register เช็ก (99) แล้วเทียบกับค่าที่ต้องได้ (263)</summary>
        public async Task<ushort> CheckConnectionAsync()
        {
            AppSettings s = settings();
            ushort value = (await rtu.ReadHoldingAsync((ushort)s.CheckRegister, 1).ConfigureAwait(false))[0];
            string expected = (s.CheckExpectedValue ?? "").Trim();
            if (expected.Length > 0 && ushort.TryParse(expected, out ushort want) && value != want)
                throw new BoardException($"board ตอบแต่ค่า register {s.CheckRegister} = {value} ไม่ใช่ {want} (board ผิดรุ่น?)");
            return value;
        }

        /// <summary>เขียน 0 ทับช่วงที่ตั้งไว้ใน ClearRanges</summary>
        /// <returns>จำนวนคำสั่งที่ส่ง (0 = ไม่ได้ตั้งช่วงไว้)</returns>
        public async Task<int> ClearAsync(Action<string> progress = null, CancellationToken ct = default(CancellationToken))
        {
            if (!TryParseRanges(settings().ClearRanges, out var blocks, out string error))
                throw new BoardException("ช่วง Register ที่ล้าง: " + error);
            await ClearAsync(blocks, progress, ct).ConfigureAwait(false);
            return blocks.Count;
        }

        /// <summary>เขียน 0 ทับ blocks ที่กำหนด (จาก TryParseRanges / SplitRange)</summary>
        public async Task ClearAsync(IReadOnlyList<(ushort Start, ushort Count)> blocks, Action<string> progress, CancellationToken ct)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (start, count) = blocks[i];
                progress?.Invoke($"ล้าง {i + 1}/{blocks.Count}: register {RangeText(start, count)}");
                try
                {
                    await rtu.WriteMultipleAsync(start, new ushort[count]).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new BoardException($"ล้างคำสั่งที่ {i + 1}/{blocks.Count} (register {RangeText(start, count)}) ไม่สำเร็จ: {ex.Message}");
                }
            }
        }

        /// <summary>เขียน SN ตาม register ที่ตั้งไว้ (Auto)</summary>
        public Task WriteSnAsync(string sn)
        {
            AppSettings s = settings();
            return WriteSnAsync(sn, s.SnStartRegister, s.SnRegisterCount);
        }

        public async Task WriteSnAsync(string sn, int start, int count)
        {
            string error = CheckRange(start, count) ?? ValidateSn(sn, count * 2);
            if (error != null) throw new BoardException(error);
            ushort[] regs = EncodeSn(sn, count, settings().SnSwapBytes);
            int done = 0;
            foreach (var (blockStart, blockCount) in SplitRange(start, count))
            {
                var part = new ushort[blockCount];
                Array.Copy(regs, done, part, 0, blockCount);
                await rtu.WriteMultipleAsync(blockStart, part).ConfigureAwait(false);
                done += blockCount;
            }
        }

        /// <summary>อ่าน SN จาก register ที่ตั้งไว้ (Auto)</summary>
        public Task<string> ReadSnAsync()
        {
            AppSettings s = settings();
            return ReadSnAsync(s.SnStartRegister, s.SnRegisterCount);
        }

        public async Task<string> ReadSnAsync(int start, int count)
        {
            return DecodeSn(await ReadRegistersAsync(start, count).ConfigureAwait(false), settings().SnSwapBytes);
        }

        public async Task<ushort[]> ReadRegistersAsync(int start, int count)
        {
            string error = CheckRange(start, count);
            if (error != null) throw new BoardException(error);
            var all = new List<ushort>(count);
            foreach (var (blockStart, blockCount) in SplitRange(start, count))
                all.AddRange(await rtu.ReadHoldingAsync(blockStart, blockCount).ConfigureAwait(false));
            return all.ToArray();
        }

        // ---------------- ช่วง Register ----------------

        /// <summary>null = ใช้ได้ (Modbus มี register 0-65535)</summary>
        public static string CheckRange(int start, int count)
        {
            if (start < 0 || start > 65535) return "Register เริ่มต้องอยู่ระหว่าง 0-65535";
            if (count < 1) return "จำนวน Register ต้องไม่น้อยกว่า 1";
            if (count > 65536 - start) return $"เริ่มที่ {start} จำนวน {count} เกิน register สุดท้าย (65535)";
            return null;
        }

        /// <summary>แบ่งช่วงเป็นคำสั่งละไม่เกิน MaxRegistersPerFrame (ต้องผ่าน CheckRange แล้ว)</summary>
        public static List<(ushort Start, ushort Count)> SplitRange(int start, int count)
        {
            var blocks = new List<(ushort Start, ushort Count)>();
            for (int done = 0; done < count; done += MaxRegistersPerFrame)
                blocks.Add(((ushort)(start + done), (ushort)Math.Min(MaxRegistersPerFrame, count - done)));
            return blocks;
        }

        /// <summary>"1-5" / "0-31,100-114,64" → คำสั่งตามลำดับที่พิมพ์ (ว่าง = ไม่มีคำสั่ง)</summary>
        public static bool TryParseRanges(string text, out List<(ushort Start, ushort Count)> blocks, out string error)
        {
            blocks = new List<(ushort Start, ushort Count)>();
            error = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            foreach (string raw in text.Split(','))
            {
                string[] ends = raw.Split('-');
                if (ends.Length > 2 || !TryParseRegister(ends[0], out ushort first) || !TryParseRegister(ends[ends.Length - 1], out ushort last))
                {
                    error = $"'{raw.Trim()}' ไม่ถูกต้อง (ใช้รูปแบบ 1-5 หรือ 0-31,100-114 และอยู่ระหว่าง 0-65535)";
                    return false;
                }
                if (last < first)
                {
                    error = $"'{raw.Trim()}' ตัวแรกต้องไม่มากกว่าตัวหลัง";
                    return false;
                }
                blocks.AddRange(SplitRange(first, last - first + 1));
            }
            return true;
        }

        private static bool TryParseRegister(string text, out ushort value) =>
            ushort.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);

        public static bool Contains(int start, int count, int register) => register >= start && register < start + count;

        public static string RangeText(int start, int count) => count == 1 ? start.ToString() : $"{start}-{start + count - 1}";

        // ---------------- แปลง SN ----------------

        /// <summary>null = ใช้ได้, อื่น ๆ = ข้อความ Error</summary>
        public static string ValidateSn(string sn, int maxLength)
        {
            if (string.IsNullOrEmpty(sn)) return "SN ว่าง";
            if (string.Equals(sn.Trim(), "ERROR", StringComparison.OrdinalIgnoreCase)) return "Keyence อ่าน QR ไม่ได้ (ERROR)";
            if (sn.Length > maxLength) return $"SN ยาว {sn.Length} ตัว เกิน {maxLength} ตัว ({maxLength / 2} register)";
            foreach (char c in sn)
                if (c < 0x20 || c > 0x7E) return $"SN มีตัวอักษรที่ไม่ใช่ ASCII ('{c}')";
            return null;
        }

        /// <summary>
        /// ASCII เติม 0 ให้ครบ registerCount × 2 byte
        /// swap = true: register ละ 2 ตัวอักษรแบบสลับ byte ("AB" → 0x4241 ส่งเป็น 42 41) ตามที่ board ต้องการ
        /// </summary>
        public static ushort[] EncodeSn(string sn, int registerCount, bool swap)
        {
            byte[] bytes = new byte[registerCount * 2];
            byte[] ascii = Encoding.ASCII.GetBytes(sn ?? "");
            if (ascii.Length > bytes.Length) throw new ArgumentException("SN ยาวเกินจำนวน register");
            Buffer.BlockCopy(ascii, 0, bytes, 0, ascii.Length);

            var regs = new ushort[registerCount];
            for (int i = 0; i < registerCount; i++)
            {
                byte first = bytes[i * 2], second = bytes[i * 2 + 1];
                regs[i] = swap ? (ushort)((second << 8) | first) : (ushort)((first << 8) | second);
            }
            return regs;
        }

        public static string DecodeSn(ushort[] regs, bool swap)
        {
            var sb = new StringBuilder(regs.Length * 2);
            foreach (ushort r in regs)
            {
                byte hi = (byte)(r >> 8), lo = (byte)r;
                char first = (char)(swap ? lo : hi), second = (char)(swap ? hi : lo);
                if (first != '\0') sb.Append(first);
                if (second != '\0') sb.Append(second);
            }
            return sb.ToString();
        }
    }
}
