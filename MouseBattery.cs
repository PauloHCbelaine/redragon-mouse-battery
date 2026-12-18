// Monitor de bateria na bandeja do Windows para mouses Redragon com chip Compx (VID 0x3554),
// testado no M916 PRO 1K. Só LÊ informações; nunca altera nenhuma configuração do mouse.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("Mouse Battery Redragon")]
[assembly: AssemblyDescription("Bateria e configuração de mouses Redragon, teclado Anne Pro 2 e dispositivos Bluetooth")]
[assembly: AssemblyProduct("Mouse Battery Redragon")]
[assembly: AssemblyCopyright("MIT · github.com/PauloHCbelaine/redragon-mouse-battery")]
[assembly: AssemblyVersion("1.10.0.0")]
[assembly: AssemblyFileVersion("1.10.0.0")]

static class Hid
{
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int flags; public IntPtr reserved; }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    // Todos os caminhos HID cujo nome contém todas as partes pedidas (ex.: "vid_3554", "col05").
    public static List<string> FindPaths(params string[] parts)
    {
        var result = new List<string>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | INTERFACEDEVICE
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int req;
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero))
                    {
                        string p = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4)).ToLowerInvariant();
                        bool all = true;
                        foreach (string part in parts) if (!p.Contains(part)) { all = false; break; }
                        if (all) result.Add(p);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);

    // Manda um relatório "feature" (o primeiro byte é o ID do relatório).
    public static bool SetFeature(SafeFileHandle h, byte[] buf) { return HidD_SetFeature(h, buf, buf.Length); }

    public static SafeFileHandle Open(string path)
    {
        return CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero); // RW, share RW, OPEN_EXISTING, OVERLAPPED
    }

    // Tamanhos dos relatórios e o "tipo" (usage) de uma coleção HID. Só lê; não fala com o aparelho.
    public class Caps { public int UsagePage, Usage, InLen, OutLen, FeatLen; }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InLen, OutLen, FeatLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] r;
        public ushort n1, n2, n3, n4, n5, n6, n7, n8, n9, n10;
    }
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out HIDP_CAPS c);

    public static Caps GetCaps(string path)
    {
        // Acesso 0: consulta sem abrir para leitura/escrita (funciona até em teclado e mouse do sistema).
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (h.IsInvalid) return null;
            IntPtr pp;
            if (!HidD_GetPreparsedData(h, out pp)) return null;
            try
            {
                HIDP_CAPS c;
                if (HidP_GetCaps(pp, out c) != 0x110000) return null;
                return new Caps { UsagePage = c.UsagePage, Usage = c.Usage, InLen = c.InLen, OutLen = c.OutLen, FeatLen = c.FeatLen };
            }
            finally { HidD_FreePreparsedData(pp); }
        }
    }
}

// ======================= Mouse Redragon (Compx) =======================

// O driver oficial da Redragon pode estar usando o mesmo canal ao mesmo tempo, então
// respostas podem se perder: cada pedido é repetido algumas vezes.
class Mouse : IDisposable
{
    FileStream fs;
    public Mouse(SafeFileHandle h) { fs = new FileStream(h, FileAccess.ReadWrite, 17, true); }
    public void Dispose() { fs.Dispose(); }

    // Um pedido por vez para o mouse, mesmo vindo de lugares diferentes do app.
    static readonly object Busy = new object();

    // cmd 0x04 = bateria; 0x08 = ler `len` bytes da memória em `addr`; 0x07 = gravar `data` em `addr`.
    public byte[] Query(byte cmd, int addr, int len, byte[] data = null)
    {
        var req = new byte[17];
        req[0] = 0x08; req[1] = cmd; req[3] = (byte)(addr >> 8); req[4] = (byte)addr;
        req[5] = (byte)(data != null ? data.Length : len);
        if (data != null) Array.Copy(data, 0, req, 6, data.Length);
        int sum = 0; for (int i = 0; i < 16; i++) sum += req[i];
        req[16] = (byte)((0x55 - sum) & 0xFF);

        lock (Busy)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                fs.Write(req, 0, 17);
                DateTime end = DateTime.Now.AddMilliseconds(400);
                while (true)
                {
                    // Uma leitura que ficou esperando na tentativa anterior continua valendo.
                    if (pending == null) { pendingBuf = new byte[17]; pending = fs.BeginRead(pendingBuf, 0, 17, null, null); }
                    TimeSpan left = end - DateTime.Now;
                    if (left <= TimeSpan.Zero || !pending.AsyncWaitHandle.WaitOne(left)) break; // sem resposta: tenta de novo
                    int n = fs.EndRead(pending);
                    byte[] buf = pendingBuf;
                    pending = null;
                    if (n >= 17 && buf[0] == 0x08 && buf[1] == cmd && buf[2] == 0 &&
                        (cmd != 0x08 && cmd != 0x07 || (buf[3] == req[3] && buf[4] == req[4])))
                        return buf;
                }
            }
        }
        return null; // fechar o handle cancela a leitura que ficou pendente
    }

    IAsyncResult pending;
    byte[] pendingBuf;

    public byte[] ReadMem(int addr, int len)
    {
        byte[] r = Query(0x08, addr, len);
        if (r == null) return null;
        var d = new byte[len]; Array.Copy(r, 6, d, 0, len); return d;
    }

    // Grava e confere lendo de volta.
    public bool WriteMem(int addr, byte[] data)
    {
        if (Query(0x07, addr, 0, data) == null) return false;
        byte[] back = ReadMem(addr, data.Length);
        if (back == null) return false;
        for (int i = 0; i < data.Length; i++) if (back[i] != data[i]) return false;
        return true;
    }

    // Valor simples gravado em par com o byte de verificação (0x55 - valor).
    public static byte[] Pair(int v) { return new[] { (byte)v, (byte)((0x55 - v) & 0xFF) }; }

    // Abre o mouse (dongle primeiro) e executa `work`. Devolve null se o mouse não responder.
    public static T With<T>(Func<Mouse, T> work) where T : class
    {
        var paths = Hid.FindPaths("vid_3554", "mi_01", "col05");
        paths.Sort((a, b) => (b.Contains("pid_f5d5") ? 1 : 0) - (a.Contains("pid_f5d5") ? 1 : 0));
        foreach (string p in paths)
        {
            try
            {
                using (var h = Hid.Open(p))
                {
                    if (h.IsInvalid) continue;
                    using (var m = new Mouse(h))
                    {
                        if (m.Query(0x04, 0, 0) == null) continue; // não está respondendo por este caminho
                        T result = work(m);
                        if (result != null) return result;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    public static MouseReading Read()
    {
        var paths = Hid.FindPaths("vid_3554", "mi_01", "col05");
        // Dongle (2.4G) primeiro, cabo depois.
        paths.Sort((a, b) => (b.Contains("pid_f5d5") ? 1 : 0) - (a.Contains("pid_f5d5") ? 1 : 0));
        var none = new MouseReading();
        none.Present = paths.Count > 0;
        if (none.Present) none.Name = ModelName(paths[0]);
        foreach (string p in paths)
        {
            try
            {
                using (var h = Hid.Open(p))
                {
                    if (h.IsInvalid) continue;
                    using (var m = new Mouse(h))
                    {
                        byte[] b = m.Query(0x04, 0, 0);
                        if (b == null || b[6] == 0 || b[6] > 100) continue;
                        var r = new MouseReading();
                        r.Present = true; r.Name = none.Name;
                        r.Ok = true; r.Percent = b[6]; r.Charging = b[7] != 0;
                        r.MilliVolts = (b[8] << 8) | b[9];
                        r.Wired = !p.Contains("pid_f5d5");

                        // Memória 0x0000: [polling, chk, nº de níveis de DPI, chk, nível ativo (0..), chk]
                        byte[] c = m.Query(0x08, 0x0000, 6);
                        if (c != null)
                        {
                            r.PollingHz = PollingHz(c[6]);
                            if (c[8] >= 1 && c[8] <= 8 && c[10] < c[8]) { r.DpiLevels = c[8]; r.DpiLevel = c[10] + 1; }
                        }
                        return r;
                    }
                }
            }
            catch { }
        }
        return none;
    }

    // O chip Compx é usado por várias marcas; os IDs do M916 PRO vêm do Config.ini do driver da Redragon.
    static string ModelName(string path)
    {
        if (path.Contains("pid_f5d5") || path.Contains("pid_f55e") || path.Contains("pid_f55f")) return "Redragon M916 PRO";
        return "Mouse (chip Compx)";
    }

    static int PollingHz(byte v)
    {
        switch (v)
        {
            case 0x08: return 125; case 0x04: return 250; case 0x02: return 500; case 0x01: return 1000;
            case 0x10: return 2000; case 0x20: return 4000; case 0x40: return 8000; default: return 0;
        }
    }
}

// Configurações do mouse. Endereços confirmados no M916 PRO 1K comparando a memória
// antes/depois de mudar cada opção no driver oficial da Redragon.
class MouseSettings
{
    public const int MaxLevels = 8;
    public int Polling = 1000;           // 0x0000
    public int Levels = 5, Active = 1;   // 0x0002 (quantidade), 0x0004 (ativo, 1..N)
    public int LodMm = 1;                // 0x000A (1 ou 2 mm)
    public int PeakSeconds = 30;         // 0x00B7 (em unidades de 10 s)
    public int[] Dpi = new int[MaxLevels]; // 0x000C + 4*i
    byte[] dpiRaw = new byte[MaxLevels * 4];

    public static readonly int[] PollingOptions = { 125, 250, 500, 1000 };
    static int PollCode(int hz) { return hz == 125 ? 0x08 : hz == 250 ? 0x04 : hz == 500 ? 0x02 : 0x01; }
    static int PollHz(int code) { return code == 0x08 ? 125 : code == 0x04 ? 250 : code == 0x02 ? 500 : 1000; }

    // DPI = (código + 1) × 50. Os 2 bits altos do código vão no 3º byte (bits 2-3 do X e do Y).
    static int DecodeDpi(byte lo, byte nib) { return ((((nib >> 2) & 3) << 8 | lo) + 1) * 50; }
    static byte[] EncodeDpi(int dpi, byte oldNib)
    {
        int v = Math.Max(0, Math.Min(519, dpi / 50 - 1));
        byte lo = (byte)(v & 0xFF);
        int hi = (v >> 8) & 3;
        byte nib = (byte)((oldNib & 0x33) | (hi << 2) | (hi << 6));
        return new[] { lo, lo, nib, (byte)((0x55 - lo - lo - nib) & 0xFF) };
    }

    public static MouseSettings Read(Mouse m)
    {
        var s = new MouseSettings();
        byte[] a = m.ReadMem(0x0000, 6), lod = m.ReadMem(0x000A, 2), peak = m.ReadMem(0x00B7, 2);
        if (a == null || lod == null || peak == null) return null;
        s.Polling = PollHz(a[0]); s.Levels = a[2]; s.Active = a[4] + 1;
        s.LodMm = lod[0]; s.PeakSeconds = peak[0] * 10;
        for (int i = 0; i < MaxLevels; i += 2)
        {
            byte[] w = m.ReadMem(0x000C + 4 * i, 8);
            if (w == null) return null;
            Array.Copy(w, 0, s.dpiRaw, 4 * i, 8);
        }
        for (int i = 0; i < MaxLevels; i++) s.Dpi[i] = DecodeDpi(s.dpiRaw[4 * i], s.dpiRaw[4 * i + 2]);
        if (s.Levels < 1 || s.Levels > MaxLevels || s.Active > s.Levels) return null;
        return s;
    }

    // Grava só o que mudou em relação a `old`. Devolve o que falhou ("" = tudo certo).
    public string Apply(Mouse m, MouseSettings old)
    {
        var errors = new List<string>();
        for (int i = 0; i < MaxLevels; i++)
            if (i < Levels && Dpi[i] != old.Dpi[i] && !m.WriteMem(0x000C + 4 * i, EncodeDpi(Dpi[i], old.dpiRaw[4 * i + 2])))
                errors.Add("DPI " + (i + 1));
        if (Levels != old.Levels && !m.WriteMem(0x0002, Mouse.Pair(Levels))) errors.Add("quantidade de níveis");
        if (Active != old.Active && !m.WriteMem(0x0004, Mouse.Pair(Active - 1))) errors.Add("nível ativo");
        if (Polling != old.Polling && !m.WriteMem(0x0000, Mouse.Pair(PollCode(Polling)))) errors.Add("polling");
        if (LodMm != old.LodMm && !m.WriteMem(0x000A, Mouse.Pair(LodMm))) errors.Add("LOD");
        if (PeakSeconds != old.PeakSeconds && !m.WriteMem(0x00B7, Mouse.Pair(PeakSeconds / 10))) errors.Add("Peak Performance");
        return string.Join(", ", errors.ToArray());
    }

    public MouseSettings Copy() { var c = (MouseSettings)MemberwiseClone(); c.Dpi = (int[])Dpi.Clone(); c.dpiRaw = (byte[])dpiRaw.Clone(); return c; }

    // Perfil salvo como texto: polling|níveis|ativo|lod|peak|dpi1,dpi2,...
    public string Serialize()
    {
        var d = new string[Levels]; for (int i = 0; i < Levels; i++) d[i] = Dpi[i].ToString();
        return Polling + "|" + Levels + "|" + Active + "|" + LodMm + "|" + PeakSeconds + "|" + string.Join(",", d);
    }

    // Aplica um perfil por cima das configurações atuais (mantém os bytes que o perfil não guarda).
    public MouseSettings WithProfile(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var p = text.Split('|');
        if (p.Length < 6) return null;
        var s = Copy();
        if (!int.TryParse(p[0], out s.Polling) || !int.TryParse(p[1], out s.Levels) || !int.TryParse(p[2], out s.Active) ||
            !int.TryParse(p[3], out s.LodMm) || !int.TryParse(p[4], out s.PeakSeconds)) return null;
        var d = p[5].Split(',');
        for (int i = 0; i < d.Length && i < MaxLevels; i++)
            if (!int.TryParse(d[i], out s.Dpi[i]) || s.Dpi[i] < 50 || s.Dpi[i] > 26000) return null;
        if (s.Levels < 1 || s.Levels > MaxLevels || s.Active < 1 || s.Active > s.Levels) return null;
        if (Array.IndexOf(PollingOptions, s.Polling) < 0 || (s.LodMm != 1 && s.LodMm != 2) || s.PeakSeconds < 10 || s.PeakSeconds > 2550) return null;
        return s;
    }
}

class MouseReading
{
    // Percent é o que o mouse informa. Enquanto carrega, a voltagem sobe e esse valor fica
    // inflado, então o app não o mostra como nível real nesse período.
    public bool Present; public string Name = "Redragon M916 PRO";
    public bool Ok; public int Percent; public bool Charging; public int MilliVolts; public bool Wired;
    public int PollingHz;
    public int DpiLevel, DpiLevels;
    public DateTime Time = DateTime.Now;
}

// ======================= Teclado Anne Pro 2 (cabo USB) =======================

// Cor única para todas as teclas, com o comando que o Annemone descobriu no ObinsKit
// (github.com/illixion/Annemone). Só funciona com o teclado no cabo USB (interface 1).
static class Keyboard
{
    static readonly string[] Pids = { "pid_8008", "pid_8009", "pid_a292", "pid_a293" };

    static string FindPath()
    {
        foreach (string p in Hid.FindPaths("vid_04d9", "mi_01"))
            foreach (string pid in Pids) if (p.Contains(pid)) return p;
        return null;
    }

    public static bool Connected { get { return FindPath() != null; } }

    public static bool SetColor(Color c)
    {
        string path = FindPath();
        if (path == null) return false;
        byte[] msg = { 0, 123, 16, 65, 16, 7, 0, 0, 125, 32, 3, 255, 1, c.R, c.G, c.B };
        Hid.Caps caps = Hid.GetCaps(path);
        int len = caps != null && caps.OutLen > 0 ? caps.OutLen : 65;
        using (var h = Hid.Open(path))
        {
            if (h.IsInvalid) return false;
            var buf = new byte[Math.Max(len, msg.Length)];
            Array.Copy(msg, buf, msg.Length);
            using (var fs = new FileStream(h, FileAccess.ReadWrite, buf.Length, true)) fs.Write(buf, 0, buf.Length);
        }
        return true;
    }
}

// Informações do Anne Pro 2 pelo Bluetooth, com o mesmo protocolo do ObinsKit (só leitura).
// Pacote: 02 7B 12 [destino<<4 | 2] 00 LEN 00 00 7D GRUPO SUB. A resposta traz GRUPO e SUB nos bytes 9 e 10.
// Dormindo, o teclado não responde: aí fica valendo a última leitura.
class AnneInfo
{
    public string Mac, KeyFw, LedFw, BleFw; public long Hours = -1; public DateTime Time;
    public int MilliVolts, Percent = -1; public DateTime BatteryTime;
}

static class AnnePro
{
    static string FindPath()
    {
        var paths = Hid.FindPaths("vid&01000d_pid&f0e0");
        foreach (string p in paths)
        {
            Hid.Caps c = Hid.GetCaps(p);
            if (c != null && c.UsagePage == 0xFF00 && c.OutLen == 19) return p;
        }
        return null;
    }

    public static bool Present { get { return FindPath() != null; } }

    public static AnneInfo Read()
    {
        string path = FindPath();
        if (path == null) return null;
        pending = null;
        var m = System.Text.RegularExpressions.Regex.Match(path, "_([0-9a-f]{12})&col");
        using (var h = Hid.Open(path))
        {
            if (h.IsInvalid) return null;
            using (var fs = new FileStream(h, FileAccess.ReadWrite, 19, true))
            {
                var info = new AnneInfo { Mac = m.Success ? m.Groups[1].Value : null, Time = DateTime.Now };
                bool any = false;
                byte[] bat = Ask(fs, 3, 0x01, 0x05);
                if (bat != null && bat.Length >= 2)
                {
                    // Mesma conta do ObinsKit: valor do ADC × 2 × 3,1 / 4095 = volts.
                    double v = BitConverter.ToUInt16(bat, 0) * 2 * 3.1 / 4095;
                    if (v > 3.0 && v < 4.5) { info.MilliVolts = (int)Math.Round(v * 1000); info.Percent = Percent(v); info.BatteryTime = DateTime.Now; any = true; }
                }
                byte[] fw = Ask(fs, 3, 0x01, 0x03);
                if (fw != null && fw.Length >= 6)
                {
                    info.KeyFw = Ver(fw[1], fw[0]); info.LedFw = Ver(fw[3], fw[2]); info.BleFw = Ver(fw[5], fw[4]); any = true;
                }
                byte[] up = Ask(fs, 3, 0x01, 0x02);
                if (up != null && up.Length >= 4) { info.Hours = BitConverter.ToUInt32(up, 0); any = true; }
                return any ? info : null; // nada respondeu: dormindo
            }
        }
    }

    static string Ver(byte major, byte minor) { return major + "." + minor.ToString("00"); }

    // Tabela de voltagem para % do ObinsKit.
    static int Percent(double v) { return (int)Math.Round(v >= 4.1 ? 100 : v >= 4.0 ? 90 + (v - 4.0) / .15 * 10 : VoltPct(v)); }

    // A mesma tabela, com casas decimais e indo até 4,20 V (bateria de lítio cheia), para medir a duração:
    // a do ObinsKit já marca 100 em 4,10 V, e o mouse passa horas acima disso.
    // Serve para qualquer bateria de lítio de uma célula, como a do mouse.
    public static double VoltPct(double v)
    {
        double p = v >= 4.2 ? 100 : v >= 4.0 ? 90 + (v - 4.0) / .2 * 10 : v >= 3.9 ? 80 + (v - 3.9) / .1 * 10 :
                   v >= 3.8 ? 70 + (v - 3.8) / .1 * 10 : v >= 3.75 ? 60 + (v - 3.75) / .05 * 10 : v >= 3.7 ? 50 + (v - 3.7) / .05 * 10 :
                   v >= 3.65 ? 40 + (v - 3.65) / .05 * 10 : v >= 3.6 ? 30 + (v - 3.6) / .05 * 10 : v >= 3.5 ? 20 + (v - 3.5) / .1 * 10 :
                   v >= 3.4 ? 10 + (v - 3.4) / .1 * 10 : 0;
        return p;
    }

    // As respostas pelo Bluetooth às vezes se perdem: tenta duas vezes.
    static byte[] Ask(FileStream fs, int dst, byte grp, byte sub)
    {
        return AskOnce(fs, dst, grp, sub) ?? AskOnce(fs, dst, grp, sub);
    }

    // Manda um pedido e devolve os dados da resposta (só respostas de um pacote).
    static byte[] AskOnce(FileStream fs, int dst, byte grp, byte sub)
    {
        var req = new byte[19];
        byte[] head = { 0x02, 0x7B, 0x12, (byte)((dst << 4) | 2), 0x00, 0x02, 0, 0, 0x7D, grp, sub };
        Array.Copy(head, req, head.Length);
        fs.Write(req, 0, req.Length);
        DateTime end = DateTime.Now.AddMilliseconds(700);
        while (true)
        {
            if (pending == null) { pendingBuf = new byte[19]; pending = fs.BeginRead(pendingBuf, 0, 19, null, null); }
            TimeSpan left = end - DateTime.Now;
            if (left <= TimeSpan.Zero || !pending.AsyncWaitHandle.WaitOne(left)) return null;
            int n = fs.EndRead(pending);
            byte[] b = pendingBuf;
            pending = null;
            if (n >= 11 && b[1] == 0x7B && b[8] == 0x7D && b[9] == grp && b[10] == sub && (b[4] & 0x80) == 0)
            {
                int len = Math.Max(0, Math.Min(b[5] - 2, n - 11));
                var d = new byte[len]; Array.Copy(b, 11, d, 0, len); return d;
            }
        }
    }

    // A leitura pendente morre junto com o handle; não vale para o próximo Read.
    [ThreadStatic] static IAsyncResult pending;
    [ThreadStatic] static byte[] pendingBuf;
}

// ======================= Headset JBL Quantum 650 (dongle 2.4G) =======================

// Mesmo pedido de leitura que o JBL QuantumENGINE usa ("informação do aparelho", item 0x000D = bateria):
// feature 0x88 na coleção de fabricante FF12; a resposta chega no input 0x86, com bit 7 = carregando e
// bits 0-6 = %. Com o headset desligado o dongle não responde. Só leitura: o app nunca usa o canal 0x06
// da coleção FF13, que mexe nas configurações internas do headset.
// Protocolo documentado em github.com/Kjerne/KJ-BatteryHub (src/drivers/jbl.cpp).
class JblReading
{
    public bool Present, Ok, Charging; public int Percent; public DateTime Time = DateTime.Now;
}

static class Jbl
{
    public const string Name = "JBL Quantum 650";

    static string FindPath(out Hid.Caps caps)
    {
        caps = null;
        foreach (string p in Hid.FindPaths("vid_0ecb&pid_2125"))
        {
            Hid.Caps c = Hid.GetCaps(p);
            if (c != null && c.UsagePage == 0xFF12 && c.FeatLen >= 11 && c.InLen >= 16) { caps = c; return p; }
        }
        return null;
    }

    public static JblReading Read()
    {
        var r = new JblReading();
        Hid.Caps caps;
        string path = FindPath(out caps);
        if (path == null) return r;
        r.Present = true;
        using (var h = Hid.Open(path))
        {
            if (h.IsInvalid) return r;
            using (var fs = new FileStream(h, FileAccess.ReadWrite, caps.InLen, true))
            {
                // Começa a escutar antes de pedir, para não perder a resposta.
                var buf = new byte[caps.InLen];
                IAsyncResult pend = fs.BeginRead(buf, 0, buf.Length, null, null);
                var req = new byte[caps.FeatLen];
                byte[] head = { 0x88, 0x00, 0xDD, 0x01, 0x00, 0x01, 0x00, 0x02, 0x00, 0x0D, 0x00 };
                Array.Copy(head, req, head.Length);
                if (!Hid.SetFeature(h, req)) return r;
                DateTime end = DateTime.Now.AddMilliseconds(1000);
                while (true)
                {
                    TimeSpan left = end - DateTime.Now;
                    if (left <= TimeSpan.Zero || !pend.AsyncWaitHandle.WaitOne(left)) return r; // headset desligado
                    int n = fs.EndRead(pend);
                    if (n >= 16 && buf[0] == 0x86 && buf[1] == 0x00 && buf[2] == 0xDD && buf[11] == 0x0D && buf[12] == 0x00)
                    {
                        int v = buf[15] & 0x7F;
                        if ((buf[10] & 0x80) == 0 && v <= 100) { r.Ok = true; r.Percent = v; r.Charging = (buf[15] & 0x80) != 0; }
                        return r;
                    }
                    buf = new byte[caps.InLen];
                    pend = fs.BeginRead(buf, 0, buf.Length, null, null);
                }
            }
        }
    }
}

// O JBL Quantum aparece no Windows como duas saídas, "Game" e "Chat", e o botão do fone mistura as duas
// dentro do próprio headset (o Windows não fica sabendo). Para o botão deixar de atrapalhar, todo o som
// vai para a saída "Game": ela vira a saída padrão para tudo, inclusive comunicação (Discord, chamadas).
// Com o botão no meio ou do lado do game, o volume fica cheio. O Windows às vezes devolve a comunicação
// para o "Chat" quando o dongle reconecta, por isso o app confere de novo a cada leitura do fone.
static class AudioRoute
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection col);
        int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice dev);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IPropertyStore ps);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore { int GetCount(out int n); int GetAt(int i, out PKey k); int GetValue(ref PKey k, out PVar v); }
    [StructLayout(LayoutKind.Sequential)] struct PKey { public Guid fmt; public int pid; }
    [StructLayout(LayoutKind.Sequential)] struct PVar { public short vt; short r1, r2, r3; public IntPtr p; IntPtr p2; }
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

    // Interface não documentada que o próprio Windows usa para trocar a saída padrão (Win 7 a 11).
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        int GetMixFormat(IntPtr a, IntPtr b);
        int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        int ResetDeviceFormat(IntPtr a);
        int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        int SetProcessingPeriod(IntPtr a, IntPtr b);
        int GetShareMode(IntPtr a, IntPtr b);
        int SetShareMode(IntPtr a, IntPtr b);
        int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigClient { }

    // Procura a saída ativa "... JBL Quantum ... Game" e a deixa como padrão nos três papéis
    // (console, multimídia e comunicação). Devolve quantos papéis precisou trocar, ou -1 se não achou.
    public static int ForceJblGame()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        IMMDeviceCollection col;
        if (en.EnumAudioEndpoints(0, 1, out col) != 0) return -1; // render, só ativas
        int n; col.GetCount(out n);
        PKey fn = new PKey(); fn.fmt = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"); fn.pid = 14;
        string game = null;
        for (int i = 0; i < n && game == null; i++)
        {
            IMMDevice d; col.Item(i, out d);
            IPropertyStore ps; if (d.OpenPropertyStore(0, out ps) != 0) continue;
            PVar v; if (ps.GetValue(ref fn, out v) != 0 || v.p == IntPtr.Zero) continue;
            string name = Marshal.PtrToStringUni(v.p);
            if (name.IndexOf("JBL Quantum", StringComparison.OrdinalIgnoreCase) >= 0 && name.IndexOf("Game", StringComparison.OrdinalIgnoreCase) >= 0)
                d.GetId(out game);
        }
        if (game == null) return -1;
        int changed = 0;
        IPolicyConfig pc = null;
        for (int role = 0; role < 3; role++)
        {
            IMMDevice cur; string id = null;
            if (en.GetDefaultAudioEndpoint(0, role, out cur) == 0) cur.GetId(out id);
            if (string.Equals(id, game, StringComparison.OrdinalIgnoreCase)) continue;
            if (pc == null) pc = (IPolicyConfig)new PolicyConfigClient();
            if (pc.SetDefaultEndpoint(game, role) == 0) changed++;
        }
        return changed;
    }
}

// Estimativa de duração da bateria, uma por dispositivo.
// Conta só o tempo em que o dispositivo esteve conectado com o PC ligado (o app aberto): PC desligado ou
// em suspensão não entra na conta. Guarda uma leitura a cada 2 min de uso e traça a reta que melhor passa
// por elas (mínimos quadrados): assim a oscilação de cada leitura se anula e a estimativa sai em ~1 h,
// sem esperar o % cair 5 pontos. Para o mouse e o Anne Pro 2 o % vem da voltagem, que muda aos poucos
// (o % que o mouse informa fica parado em 100 por horas). Tudo fica no registro: vale depois de
// reiniciar, e a taxa de uma descarga continua valendo na próxima até ela ter dados para medir de novo.
class Drain
{
    const string Root = @"Software\MouseBatteryRedragon\Drain";
    const double MaxGapHours = 10.0 / 60; // intervalo maior que isso entre leituras = PC estava suspenso
    const double SampleHours = 2.0 / 60;  // uma amostra a cada 2 min de uso
    const double MinSpanHours = 1;        // medição mínima antes de estimar
    const double MinT = 4;                // a queda tem que ser 4x maior que a incerteza da reta
    const int MaxSamples = 400;

    string name;
    double rise;                    // subida que conta como "carregou"
    double hours;                   // horas conectado, acumuladas desde sempre
    double low = -1, last = -1;     // menor % e último % da descarga atual
    List<double[]> samples = new List<double[]>(); // [horas, %] da descarga atual
    double perPct = -1;             // horas por ponto de bateria, da última medição boa
    DateTime lastTick, lastSave;

    // `rise`: quanto o % precisa subir para valer como recarga. Para % calculado pela voltagem ele é
    // maior, porque a voltagem sobe um pouco sozinha quando o aparelho para de gastar (luz apaga, mouse dorme).
    public Drain(string name, double rise)
    {
        this.rise = rise;
        this.name = Regex.Replace(name, "[^A-Za-z0-9_&-]", "_");
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Root + "\\" + this.name))
                if (k != null)
                {
                    hours = Num(k.GetValue("Hours"), 0);
                    perPct = Num(k.GetValue("PerPct"), -1);
                    low = Num(k.GetValue("Low"), -1); last = Num(k.GetValue("Last"), -1);
                    foreach (string s in (k.GetValue("Samples") as string ?? "").Split(';'))
                    {
                        string[] p = s.Split(':');
                        if (p.Length == 2) samples.Add(new[] { Num(p[0], 0), Num(p[1], 0) });
                    }
                    if (samples.Count > 0) Fit(); // já mostra a estimativa ao abrir o app
                }
        }
        catch { }
    }

    static double Num(object v, double def)
    {
        double d;
        return v != null && double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : def;
    }

    // Chamado a cada atualização do app: soma o tempo enquanto o dispositivo está conectado.
    public void Tick(bool connected, DateTime now)
    {
        if (connected && lastTick != DateTime.MinValue)
        {
            double h = (now - lastTick).TotalHours;
            if (h > 0) hours += Math.Min(h, MaxGapHours);
        }
        lastTick = now;
        if ((now - lastSave).TotalMinutes >= 5) Save();
    }

    // Uma leitura de bateria (pode ter casas decimais). Carregando, ou subiu bastante (carregou longe do
    // app): começa outra descarga. Cheio (100) não entra, porque aí o % ainda não começou a cair.
    public void Reading(double pct, bool charging)
    {
        if (pct < 0) return;
        last = pct;
        if (charging || pct >= 99.5) { if (samples.Count > 0) { samples.Clear(); low = -1; Save(); } return; }
        if (samples.Count == 0 || pct >= low + rise) { samples.Clear(); low = pct; Add(pct); return; }
        low = Math.Min(low, pct);
        if (hours - samples[samples.Count - 1][0] < SampleHours) return;
        Add(pct);
        Fit();
    }

    void Add(double pct)
    {
        samples.Add(new[] { hours, pct });
        if (samples.Count > MaxSamples) // fica com uma a cada duas, mantendo a primeira
        {
            var keep = new List<double[]>();
            for (int i = 0; i < samples.Count; i += 2) keep.Add(samples[i]);
            samples = keep;
        }
        Save();
    }

    // Reta de mínimos quadrados: inclinação = pontos por hora (negativa quando descarrega).
    void Fit()
    {
        int n = samples.Count;
        double span = samples[n - 1][0] - samples[0][0];
        if (n < 10 || span < MinSpanHours) return;
        double mx = 0, my = 0;
        foreach (var s in samples) { mx += s[0]; my += s[1]; }
        mx /= n; my /= n;
        double sxy = 0, sxx = 0;
        foreach (var s in samples) { sxy += (s[0] - mx) * (s[1] - my); sxx += (s[0] - mx) * (s[0] - mx); }
        if (sxx <= 0) return;
        double slope = sxy / sxx;
        if (slope >= 0) return;
        // Em vez de esperar uma queda mínima (o mouse gasta tão pouco que leva horas para cair 1 ponto),
        // confere se a tendência é clara: a inclinação precisa ser bem maior que a incerteza dela.
        double sse = 0;
        foreach (var s in samples) { double r = s[1] - (my + slope * (s[0] - mx)); sse += r * r; }
        double err = Math.Sqrt(sse / (n - 2) / sxx);
        if (err > 0 && -slope / err < MinT) return;
        perPct = -1 / slope;
    }

    // Horas de uso restantes com o % mais recente, ou -1 se ainda não deu para medir.
    public double HoursLeft() { return perPct > 0 && last >= 0 ? perPct * last : -1; }

    // Quanto tempo de uso a descarga atual já tem (para mostrar o progresso da medição).
    public double MeasuredHours { get { return samples.Count > 0 ? hours - samples[0][0] : 0; } }

    public static string Text(double h)
    {
        if (h < 0) return null;
        if (h < 1) return "menos de 1 h";
        return "~" + (h < 100 ? h.ToString("0") + " h" : (h / 24).ToString("0", CultureInfo.GetCultureInfo("pt-BR")) + " dias");
    }

    void Save()
    {
        lastSave = DateTime.Now;
        try
        {
            var sb = new StringBuilder();
            foreach (var s in samples)
                sb.Append(s[0].ToString("0.####", CultureInfo.InvariantCulture)).Append(':').Append(s[1].ToString("0.##", CultureInfo.InvariantCulture)).Append(';');
            using (var k = Registry.CurrentUser.CreateSubKey(Root + "\\" + name))
            {
                k.SetValue("Hours", hours.ToString("R", CultureInfo.InvariantCulture));
                k.SetValue("PerPct", perPct.ToString("R", CultureInfo.InvariantCulture));
                k.SetValue("Low", low.ToString("R", CultureInfo.InvariantCulture));
                k.SetValue("Last", last.ToString("R", CultureInfo.InvariantCulture));
                k.SetValue("Samples", sb.ToString());
                foreach (string old in new[] { "StartHours", "StartPct", "LastPct" }) k.DeleteValue(old, false);
            }
        }
        catch { }
    }
}

// Perfis guardados no registro do usuário.
static class Profiles
{
    const string Key = @"Software\MouseBatteryRedragon\Profiles";
    public static string[] Names()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(Key))
        {
            var n = k == null ? new string[0] : k.GetValueNames();
            Array.Sort(n, StringComparer.CurrentCultureIgnoreCase);
            return n;
        }
    }
    public static string Get(string name) { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k == null ? null : k.GetValue(name) as string; }
    public static void Save(string name, string data) { using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue(name, data); }
    public static void Delete(string name) { using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.DeleteValue(name, false); }
}

// ======================= Dispositivos Bluetooth =======================

// O Windows guarda a bateria dos dispositivos Bluetooth LE (teclados, controles, fones…) como
// propriedades do próprio dispositivo. Basta ler, sem falar com o aparelho.
class BtDevice
{
    public string Id, Name, Category; public int Percent; public bool Charging, Connected; public DateTime Updated;
}

static class Bluetooth
{
    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid fmtid; public uint pid; public DEVPROPKEY(string g, uint p) { fmtid = new Guid(g); pid = p; } }
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, int idx, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int req, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    static DEVPROPKEY KBattery = new DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
    static DEVPROPKEY KCharging = new DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 3);
    static DEVPROPKEY KUpdated = new DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 7);
    static DEVPROPKEY KName = new DEVPROPKEY("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);     // FriendlyName
    static DEVPROPKEY KInstance = new DEVPROPKEY("78C34FC8-104A-4ACA-9EA4-524D52996E57", 256); // InstanceId
    static DEVPROPKEY KCategory = new DEVPROPKEY("78C34FC8-104A-4ACA-9EA4-524D52996E57", 90);  // DeviceContainer_Category
    static DEVPROPKEY KConnected = new DEVPROPKEY("83DA6326-97A6-4088-9453-A1923F573B29", 15); // conectado agora (o pareado continua na lista)

    static byte[] Get(IntPtr set, ref SP_DEVINFO_DATA d, DEVPROPKEY k)
    {
        uint type; int req;
        var buf = new byte[1024];
        return SetupDiGetDevicePropertyW(set, ref d, ref k, out type, buf, buf.Length, out req, 0) ? Trim(buf, req) : null;
    }
    static byte[] Trim(byte[] b, int n) { var r = new byte[n]; Array.Copy(b, r, n); return r; }
    static string Str(byte[] b) { return b == null ? null : Encoding.Unicode.GetString(b).Split('\0')[0]; }

    public static List<BtDevice> List()
    {
        var list = new List<BtDevice>();
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "BTHLE", IntPtr.Zero, 0x6); // ALLCLASSES | PRESENT
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                byte[] bat = Get(set, ref d, KBattery);
                if (bat == null || bat.Length < 1 || bat[0] > 100) continue;
                var dev = new BtDevice();
                dev.Percent = bat[0];
                byte[] ch = Get(set, ref d, KCharging);
                dev.Charging = ch != null && ch.Length > 0 && ch[0] != 0;
                byte[] up = Get(set, ref d, KUpdated);
                if (up != null && up.Length >= 8) dev.Updated = DateTime.FromFileTime(BitConverter.ToInt64(up, 0));
                dev.Name = Str(Get(set, ref d, KName)) ?? "Bluetooth";
                dev.Id = Str(Get(set, ref d, KInstance)) ?? dev.Name;
                dev.Category = Str(Get(set, ref d, KCategory)) ?? "";
                byte[] con = Get(set, ref d, KConnected);
                dev.Connected = con != null && con.Length > 0 && con[0] != 0;
                list.Add(dev);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }
}

// ======================= App da bandeja =======================

class App : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string CfgKey = @"Software\MouseBatteryRedragon";
    const string AppName = "MouseBatteryRedragon";
    const string ShowEventName = "MouseBatteryRedragon_ShowPanel";
    const string RepoApi = "https://api.github.com/repos/PauloHCbelaine/redragon-mouse-battery/releases/latest";
    static readonly int[] Intervals = { 5, 10, 30, 60, 300 };
    public static readonly Version AppVersion = Assembly.GetExecutingAssembly().GetName().Version;
    public static string VersionText { get { return AppVersion.Major + "." + AppVersion.Minor + "." + AppVersion.Build; } }

    public static void LogError(Exception e)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "erros.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " v" + VersionText + " " + e + "\r\n\r\n");
        }
        catch { }
    }

    NotifyIcon mouseTray = new NotifyIcon();
    System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    ToolStripMenuItem startupItem, jblGameItem;
    bool jblGameOnly;
    List<ToolStripMenuItem> intervalItems = new List<ToolStripMenuItem>();
    Control ui = new Control();
    volatile bool busy;

    MouseReading mouse;
    bool mouseOnline;
    int mouseRealPct = -1; DateTime mouseRealTime; // último nível real (sem cabo)
    bool warned20, warned10, notifiedFull;
    Drain mouseDrain = new Drain("mouse", 15);
    Dictionary<string, Drain> drains = new Dictionary<string, Drain>();

    Drain DrainFor(string key, double rise)
    {
        Drain d;
        if (!drains.TryGetValue(key, out d)) drains[key] = d = new Drain(key, rise);
        return d;
    }

    // Bluetooth: um ícone por dispositivo escolhido.
    ContextMenuStrip menu = new ContextMenuStrip();
    ToolStripMenuItem btMenu = new ToolStripMenuItem("Dispositivos Bluetooth");
    ToolStripMenuItem profilesMenu = new ToolStripMenuItem("Perfis do mouse");
    ToolStripMenuItem keyboardMenu = new ToolStripMenuItem("Cor do teclado (Anne Pro 2)");
    SettingsWindow settingsForm;
    Dictionary<string, NotifyIcon> btTrays = new Dictionary<string, NotifyIcon>();
    List<BtDevice> bt = new List<BtDevice>();
    AnneInfo anne; bool anneBusy, anneSilent; DateTime anneNext;
    HashSet<string> btWarned = new HashSet<string>();
    HashSet<string> btShown, btHidden; // escolhas do usuário; sem escolha = mostra se atualizou nos últimos 3 dias

    App()
    {
        ui.CreateControl();
        LoadSaved();

        menu.Renderer = new ThemedRenderer();
        ToolStripManager.Renderer = menu.Renderer;
        menu.Font = Theme.Font(9.5f);
        var open = menu.Items.Add("Abrir painel", null, delegate { ShowDetails(); });
        open.Font = Theme.Semibold(9.5f);
        menu.Items.Add("Atualizar agora", null, delegate { RefreshMouse(); RefreshBt(); });
        btMenu.DropDownItems.Add("(nenhum)");
        btMenu.DropDownOpening += delegate { BuildBtMenu(); };
        menu.Items.Add(btMenu);
        menu.Items.Add(new ToolStripSeparator());
        var configItem = menu.Items.Add("Configurar mouse (Compx)…", null, delegate { OpenSettings(); });
        // A edição só existe para os mouses com chip Compx (Redragon e parecidos).
        menu.Opening += delegate { configItem.Enabled = profilesMenu.Enabled = compxPresent || mouseOnline; };
        profilesMenu.DropDownItems.Add("(nenhum)");
        profilesMenu.DropDownOpening += delegate { BuildProfilesMenu(); };
        menu.Items.Add(profilesMenu);
        keyboardMenu.DropDownItems.Add("(nenhum)");
        keyboardMenu.DropDownOpening += delegate { BuildKeyboardMenu(); };
        menu.Items.Add(keyboardMenu);
        jblGameOnly = Load("JblGameOnly") is int && (int)Load("JblGameOnly") == 1;
        jblGameItem = new ToolStripMenuItem("Fone JBL: todo o som pelo canal Game", null, delegate { ToggleJblGame(); });
        jblGameItem.ToolTipText = "Desliga na prática o botão de game/chat: tudo toca pela saída Game, inclusive Discord e chamadas.";
        jblGameItem.Checked = jblGameOnly;
        menu.Items.Add(jblGameItem);
        menu.Items.Add(new ToolStripSeparator());
        var freq = new ToolStripMenuItem("Atualizar a cada");
        foreach (int s in Intervals)
        {
            int sec = s;
            var it = new ToolStripMenuItem(sec < 60 ? sec + " segundos" : (sec / 60) + (sec == 60 ? " minuto" : " minutos"), null,
                delegate { SetInterval(sec); });
            it.Tag = sec;
            intervalItems.Add(it);
            freq.DropDownItems.Add(it);
        }
        menu.Items.Add(freq);
        startupItem = new ToolStripMenuItem("Iniciar com o Windows", null, delegate { ToggleStartup(); });
        startupItem.Checked = IsStartupEnabled();
        menu.Items.Add(startupItem);
        menu.Items.Add("Verificar atualizações (v" + VersionText + ")", null, delegate { CheckUpdates(); });
        menu.Items.Add("Gerar diagnóstico", null, delegate { MakeDiagnostics(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, delegate
        {
            SystemEvents.UserPreferenceChanged -= OnThemeChanged;
            mouseTray.Visible = false;
            foreach (var t in btTrays.Values) t.Visible = false;
            ajazzTray.Visible = jblTray.Visible = false;
            Application.Exit();
        });

        FixStartupPath();
        SystemEvents.UserPreferenceChanged += OnThemeChanged;
        ListenForSecondLaunch();

        Attach(mouseTray);
        SetIcon(mouseTray, Icons.Mouse("…", Color.Gray, false), "Mouse: lendo…");
        mouseTray.Visible = true;

        timer.Tick += delegate { RefreshMouse(); RefreshBt(); };
        SetInterval(LoadInterval());
        RefreshMouse();
        RefreshBt();
    }

    // Trocou o tema claro/escuro ou a cor de destaque do Windows: o app acompanha.
    void OnThemeChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
        try { ui.BeginInvoke((Action)delegate { Theme.Load(); menu.Invalidate(); }); } catch { }
    }

    // Abrir o .exe de novo com o app já rodando: a segunda cópia avisa esta, que abre o painel.
    void ListenForSecondLaunch()
    {
        EventWaitHandle ev;
        try { ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); } catch { return; }
        var t = new Thread(() =>
        {
            while (ev.WaitOne())
                try { ui.BeginInvoke((Action)delegate { if (flyout == null || flyout.IsDisposed) ShowDetails(); }); } catch { }
        });
        t.IsBackground = true; t.Start();
    }

    // Se o .exe mudou de pasta, "Iniciar com o Windows" passa a apontar para o lugar novo.
    static void FixStartupPath()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                string want = "\"" + Application.ExecutablePath + "\"";
                var cur = k == null ? null : k.GetValue(AppName) as string;
                if (cur != null && !string.Equals(cur, want, StringComparison.OrdinalIgnoreCase)) k.SetValue(AppName, want);
            }
        }
        catch { }
    }

    // Compara com a última versão publicada no GitHub (só quando o usuário pede).
    void CheckUpdates()
    {
        InBackground(ui, () =>
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "MouseBatteryRedragon/" + VersionText;
                wc.Encoding = Encoding.UTF8;
                return wc.DownloadString(RepoApi);
            }
        }, json =>
        {
            Match tag = json == null ? Match.Empty : Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9.]+)\"");
            Match url = json == null ? Match.Empty : Regex.Match(json, "\"html_url\"\\s*:\\s*\"(https://github.com/[^\"]+/releases/tag/[^\"]+)\"");
            Version latest;
            if (!tag.Success || !Version.TryParse(tag.Groups[1].Value, out latest))
            {
                Notify(4000, "Atualizações", "Não consegui verificar agora. Confira a internet e tente de novo.", ToolTipIcon.Warning);
                return;
            }
            if (latest > new Version(AppVersion.Major, AppVersion.Minor, AppVersion.Build))
            {
                if (MessageBox.Show("A versão " + latest + " está disponível (você usa a " + VersionText + ").\n\nAbrir a página de download?",
                        "Atualização disponível", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes && url.Success)
                    try { Process.Start(url.Groups[1].Value); } catch { }
            }
            else Notify(3000, "Atualizações", "Você já está na versão mais recente (" + VersionText + ").", ToolTipIcon.Info);
        });
    }

    // Arquivo de diagnóstico para quando um mouse não é reconhecido: o que o app achou, as respostas
    // brutas e a lista de dispositivos HID (só IDs e tamanhos; nada pessoal). Só leitura.
    public static string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Mouse Battery Redragon v" + VersionText + " — diagnóstico");
        sb.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " · " + Environment.OSVersion);
        sb.AppendLine();

        sb.AppendLine("== Mouse Compx (Redragon e outros, VID 3554) ==");
        var r = Mouse.Read();
        sb.AppendLine(r.Ok ? "Bateria " + r.Percent + "% carregando=" + r.Charging + " " + r.MilliVolts + " mV cabo=" + r.Wired + " polling=" + r.PollingHz
                          : (r.Present ? "Encontrado, mas não respondeu" : "Não encontrado"));
        sb.AppendLine();

        sb.AppendLine("== AJAZZ família Telink (VID 248A/249A) ==");
        var log = new List<string>();
        var a = Ajazz.Read(log);
        foreach (string l in log) sb.AppendLine(l);
        sb.AppendLine(a.Ok ? "Resultado: " + a.Percent + "% carregando=" + a.Charging + " cabo=" + a.Wired : "Resultado: sem leitura");
        sb.AppendLine();

        sb.AppendLine("== Bluetooth (bateria guardada pelo Windows) ==");
        try { foreach (var d in Bluetooth.List()) sb.AppendLine(d.Name + ": " + d.Percent + "% conectado=" + d.Connected + " atualizado " + d.Updated.ToString("yyyy-MM-dd HH:mm") + " categoria=" + d.Category); }
        catch (Exception e) { sb.AppendLine("erro: " + e.Message); }
        sb.AppendLine(DescribeAnne());
        sb.AppendLine(DescribeJbl());
        sb.AppendLine();

        sb.AppendLine("== Todos os dispositivos HID (caminho · page:usage · tamanhos in/out/feature) ==");
        var all = Hid.FindPaths();
        all.Sort(StringComparer.Ordinal);
        foreach (string p in all)
        {
            Hid.Caps c = Hid.GetCaps(p);
            sb.AppendLine(p + (c == null ? "  (sem acesso)" :
                string.Format("  · {0:X4}:{1:X4} · {2}/{3}/{4}", c.UsagePage, c.Usage, c.InLen, c.OutLen, c.FeatLen)));
        }
        return sb.ToString();
    }

    static string Zeros(int n) { var z = new string[n]; for (int i = 0; i < n; i++) z[i] = "00"; return string.Join(" ", z); }

    // Confere o leitor do AJAZZ com respostas reais capturadas no AJ179 V2 MAX (HaloBattery #246).
    static string SelfTest()
    {
        Func<string, byte[]> hex = s => Array.ConvertAll(s.Split(' '), x => Convert.ToByte(x, 16));
        string pad = Zeros(15);
        var cases = new[]
        {
            // info, 75 %, fora do cabo (byte 14 = 01), checksum 49
            new { Name = "info 75%", Frame = "00 10 00 01 0b 4e 36 32 35 00 00 11 01 00 4b 01 00 " + pad + " 49", Want = "info 75 False" },
            // mesmo quadro sem o report id na frente
            new { Name = "info sem report id", Frame = "10 00 01 0b 4e 36 32 35 00 00 11 01 00 4b 01 00 " + pad + " 49", Want = "info 75 False" },
            // carregando (byte 14 = 00); checksum muda de 49 para 48
            new { Name = "info carregando", Frame = "00 10 00 01 0b 4e 36 32 35 00 00 11 01 00 4b 00 00 " + pad + " 48", Want = "info 75 True" },
            // checksum errado: deve recusar
            new { Name = "checksum errado", Frame = "00 10 00 01 0b 4e 36 32 35 00 00 11 01 00 4b 01 00 " + pad + " 50", Want = "recusado" },
            // aviso espontâneo do dongle
            new { Name = "aviso c0 01 4a", Frame = "00 c0 01 4a " + Zeros(29), Want = "aviso 74 " },
            // aviso de link caído: deve recusar
            new { Name = "aviso c0 00", Frame = "00 c0 00 4a " + Zeros(29), Want = "recusado" },
        };
        var sb = new StringBuilder();
        int ok = 0;
        foreach (var c in cases)
        {
            byte[] f = hex(c.Frame);
            string kind; int lvl; bool? ch;
            string got = Ajazz.Parse(f, f.Length, out kind, out lvl, out ch) ? kind + " " + lvl + " " + ch : "recusado";
            bool pass = got == c.Want;
            if (pass) ok++;
            sb.AppendLine((pass ? "OK    " : "FALHOU") + "  " + c.Name + "  -> " + got + (pass ? "" : "  (esperado: " + c.Want + ")"));
        }
        sb.AppendLine(ok + "/" + cases.Length + " passaram");
        return sb.ToString();
    }

    void MakeDiagnostics()
    {
        Notify(3000, "Diagnóstico", "Gerando o arquivo… mexa no mouse para ele estar acordado.", ToolTipIcon.Info);
        InBackground(ui, () => BuildDiagnostics(), text =>
        {
            if (text == null) { Notify(4000, "Diagnóstico", "Não consegui gerar o arquivo.", ToolTipIcon.Warning); return; }
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MouseBattery-diagnostico.txt");
            try { File.WriteAllText(file, text, Encoding.UTF8); Process.Start(file); }
            catch (Exception e) { LogError(e); Notify(4000, "Diagnóstico", "Não consegui salvar na Área de Trabalho.", ToolTipIcon.Warning); }
        });
    }

    // Aviso geral do app: sai pelo primeiro ícone visível na bandeja.
    void Notify(int ms, string title, string text, ToolTipIcon icon)
    {
        NotifyIcon t = mouseTray.Visible ? mouseTray : ajazzTray.Visible ? ajazzTray : jblTray.Visible ? jblTray : null;
        if (t == null) foreach (var b in btTrays.Values) if (b.Visible) { t = b; break; }
        (t ?? mouseTray).ShowBalloonTip(ms, title, text, icon);
    }

    void Attach(NotifyIcon t)
    {
        t.ContextMenuStrip = menu;
        t.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowDetails(); };
    }

    // ---------- edição do mouse ----------

    // Lê o estado atual do mouse e grava só as diferenças. null = mouse não respondeu.
    public static string ApplySettings(MouseSettings ignored, MouseSettings wanted)
    {
        return Mouse.With(m =>
        {
            var now = MouseSettings.Read(m);
            return now == null ? null : wanted.Apply(m, now);
        });
    }

    // Roda `work` fora da linha da interface (falar com o mouse pode levar alguns segundos)
    // e entrega o resultado em `done` de volta na interface.
    public static void InBackground<T>(System.Windows.Forms.Control owner, Func<T> work, Action<T> done)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            T result = default(T);
            try { result = work(); } catch (Exception e) { LogError(e); }
            try { if (!owner.IsDisposed) owner.BeginInvoke((Action)delegate { done(result); }); } catch { }
        });
    }

    bool openingSettings;

    void OpenSettings()
    {
        if (settingsForm != null && !settingsForm.IsDisposed) { settingsForm.Activate(); return; }
        if (openingSettings) return;
        openingSettings = true;
        InBackground(ui, () => Mouse.With(m => MouseSettings.Read(m)), s =>
        {
            openingSettings = false;
            if (s == null)
            {
                Notify(5000, "Configurar mouse", "O mouse não respondeu. Mexa nele para acordar e tente de novo.", ToolTipIcon.Warning);
                return;
            }
            settingsForm = new SettingsWindow(s);
            settingsForm.FormClosed += delegate { RefreshMouse(); };
            settingsForm.Show();
            settingsForm.Activate();
        });
    }

    void BuildProfilesMenu()
    {
        profilesMenu.DropDownItems.Clear();
        string[] names = Profiles.Names();
        if (names.Length == 0)
            profilesMenu.DropDownItems.Add("(crie perfis em \"Configurar mouse\")").Enabled = false;
        foreach (string n in names)
        {
            string name = n;
            profilesMenu.DropDownItems.Add(name, null, delegate { ApplyProfile(name); });
        }
    }

    void ApplyProfile(string name)
    {
        string data = Profiles.Get(name);
        InBackground(ui, () => Mouse.With(m =>
        {
            var now = MouseSettings.Read(m);
            if (now == null) return null;
            var wanted = now.WithProfile(data);
            return wanted == null ? "o perfil salvo está inválido" : wanted.Apply(m, now);
        }), err =>
        {
            if (err == null) Notify(5000, "Perfil não aplicado", "O mouse não respondeu. Mexa nele para acordar e tente de novo.", ToolTipIcon.Warning);
            else if (err.Length > 0) Notify(5000, "Perfil \"" + name + "\" com problema", "Não gravou: " + err, ToolTipIcon.Warning);
            else Notify(3000, "Perfil \"" + name + "\" aplicado", "Configurações gravadas no mouse.", ToolTipIcon.Info);
            RefreshMouse();
        });
    }

    // ---------- cor do teclado ----------

    static readonly string[] ColorNames = { "Branco", "Vermelho", "Verde", "Azul", "Roxo", "Ciano", "Amarelo", "Laranja", "Desligado" };
    static readonly Color[] ColorValues = { Color.White, Color.Red, Color.Lime, Color.Blue, Color.FromArgb(160, 0, 255),
        Color.Cyan, Color.Yellow, Color.FromArgb(255, 100, 0), Color.Black };

    void BuildKeyboardMenu()
    {
        keyboardMenu.DropDownItems.Clear();
        if (!Keyboard.Connected)
        {
            keyboardMenu.DropDownItems.Add("(ligue o teclado no cabo USB)").Enabled = false;
            return;
        }
        for (int i = 0; i < ColorNames.Length; i++)
        {
            Color c = ColorValues[i];
            var it = new ToolStripMenuItem(ColorNames[i], Swatch(c), delegate { SetKeyboardColor(c); });
            keyboardMenu.DropDownItems.Add(it);
        }
        keyboardMenu.DropDownItems.Add(new ToolStripSeparator());
        keyboardMenu.DropDownItems.Add("Outra cor…", null, delegate
        {
            using (var dlg = new ColorDialog { FullOpen = true })
                if (dlg.ShowDialog() == DialogResult.OK) SetKeyboardColor(dlg.Color);
        });
    }

    static Bitmap Swatch(Color c)
    {
        var b = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(b)) { g.Clear(c); g.DrawRectangle(Pens.Gray, 0, 0, 15, 15); }
        return b;
    }

    void SetKeyboardColor(Color c)
    {
        bool ok = false;
        try { ok = Keyboard.SetColor(c); } catch { }
        if (!ok) Notify(4000, "Teclado", "Não consegui falar com o teclado. Ele está no cabo USB?", ToolTipIcon.Warning);
    }

    // ---------- Bluetooth ----------

    void RefreshBt()
    {
        try { bt = Bluetooth.List(); } catch { return; }
        ApplyAnne();
        var seen = new HashSet<string>();
        DateTime now = DateTime.Now;
        foreach (var d in bt)
        {
            seen.Add(d.Id);
            // Duração: soma o tempo conectado. O Anne Pro 2 recebe as leituras em RefreshAnne (o valor do
            // Windows para ele não é confiável); os outros, a bateria do Windows enquanto estão conectados.
            bool isAnne = IsAnne(d);
            Drain dr = DrainOf(d);
            dr.Tick(d.Connected, now);
            if (!isAnne && d.Connected) dr.Reading(d.Percent, d.Charging);

            NotifyIcon t;
            if (!btTrays.TryGetValue(d.Id, out t)) { t = new NotifyIcon(); Attach(t); btTrays[d.Id] = t; }
            bool offline = !d.Connected;
            Color c = offline ? Color.Gray : d.Charging ? Color.DeepSkyBlue : LevelColor(d.Percent);
            string state = d.Charging ? "carregando" : offline ? "desconectado" : isAnne && anneSilent ? "em repouso" : "conectado";
            SetIcon(t, Icons.Bluetooth(d.Charging ? "" : d.Percent >= 100 ? "F" : d.Percent.ToString(), c, d.Charging),
                d.Name + ": " + d.Percent + "% · " + state + "\n" + (offline ? "Última leitura " : "Atualizado ") + When(d.Updated));
            t.Visible = IsShown(d);

            if (d.Charging || d.Percent > 25 || offline) btWarned.Remove(d.Id);
            else if (d.Percent <= 20 && t.Visible && btWarned.Add(d.Id))
                t.ShowBalloonTip(8000, "Bateria baixa: " + d.Name, "Restam " + d.Percent + "%.", ToolTipIcon.Info);
        }
        foreach (var id in new List<string>(btTrays.Keys))
            if (!seen.Contains(id)) { btTrays[id].Visible = false; btTrays[id].Dispose(); btTrays.Remove(id); }
        UpdateTrayVisibility();
        UpdateFlyout();
        RefreshAnne();
    }

    // Bateria, firmware e horas ligado do Anne Pro 2, lidos do próprio teclado enquanto ele está conectado.
    // Sem resposta com o Bluetooth conectado = teclado em repouso (acorda numa tecla); aí tenta a cada 30 s.
    void RefreshAnne()
    {
        if (anneBusy || DateTime.Now < anneNext) return;
        BtDevice dev = null;
        foreach (var d in bt) if (IsAnne(d) || anne == null && d.Name == "AnnePro2") dev = d;
        if (dev != null && !dev.Connected) { anneSilent = false; return; } // desconectado: nem tenta
        anneBusy = true;
        InBackground(ui, () => { try { return AnnePro.Read(); } catch { return null; } }, r =>
        {
            anneBusy = false;
            bool wasSilent = anneSilent;
            anneSilent = r == null && AnnePro.Present;
            if (r != null)
            {
                bool freshBattery = r.Percent >= 0;
                // O que não respondeu desta vez fica com o valor anterior.
                if (anne != null)
                {
                    if (r.KeyFw == null) { r.KeyFw = anne.KeyFw; r.LedFw = anne.LedFw; r.BleFw = anne.BleFw; }
                    if (r.Hours < 0) r.Hours = anne.Hours;
                    if (r.Percent < 0) { r.Percent = anne.Percent; r.MilliVolts = anne.MilliVolts; r.BatteryTime = anne.BatteryTime; }
                }
                anne = r;
                if (freshBattery && r.Mac != null)
                {
                    DrainFor("anne_" + r.Mac, 15).Reading(AnnePro.VoltPct(r.MilliVolts / 1000.0), false);
                    Save("AnneLast", r.Mac + ";" + r.Percent + ";" + r.MilliVolts + ";" + r.BatteryTime.Ticks);
                }
                // Acordado: confere de novo em 5 min (perguntar sempre poderia impedir o teclado de dormir).
                anneNext = DateTime.Now.AddMinutes(r.KeyFw != null && freshBattery ? 5 : 1);
                RefreshBt();
            }
            else
            {
                anneNext = DateTime.Now.AddSeconds(30);
                if (!wasSilent && anneSilent) RefreshBt();
            }
        });
    }

    bool IsAnne(BtDevice d) { return anne != null && anne.Mac != null && d.Id.ToLowerInvariant().Contains(anne.Mac); }

    Drain DrainOf(BtDevice d) { return IsAnne(d) ? DrainFor("anne_" + anne.Mac, 15) : DrainFor("bt_" + d.Id, 5); }

    // O Windows às vezes guarda um valor errado para o Anne Pro 2 (ex.: 0% "carregando" depois de reconectar).
    // Vale o que o próprio teclado informou, a não ser que o Windows tenha um valor bem mais novo.
    void ApplyAnne()
    {
        if (anne == null || anne.Mac == null || anne.Percent < 0) return;
        foreach (var d in bt)
        {
            if (!IsAnne(d)) continue;
            if (anne.BatteryTime < d.Updated.AddHours(-1) && d.Percent > 0 && !d.Charging) continue;
            d.Percent = anne.Percent;
            d.Charging = false;
            d.Updated = anne.BatteryTime;
        }
    }

    static string DescribeAnne()
    {
        try
        {
            if (!AnnePro.Present) return "Anne Pro 2 (Bluetooth): não encontrado";
            AnneInfo a = AnnePro.Read();
            if (a == null) return "Anne Pro 2 (Bluetooth): sem resposta (dormindo?)";
            return "Anne Pro 2 (Bluetooth): mac=" + a.Mac + " firmware teclas=" + a.KeyFw + " led=" + a.LedFw + " ble=" + a.BleFw + " horas=" + a.Hours + " bateria=" + a.Percent + "% " + a.MilliVolts + "mV";
        }
        catch (Exception e) { return "Anne Pro 2 (Bluetooth): erro " + e.Message; }
    }

    bool IsShown(BtDevice d)
    {
        if (btShown.Contains(d.Id)) return true;
        if (btHidden.Contains(d.Id)) return false;
        return d.Updated != DateTime.MinValue && (DateTime.Now - d.Updated).TotalDays <= 3;
    }

    void BuildBtMenu()
    {
        btMenu.DropDownItems.Clear();
        if (bt.Count == 0) { btMenu.DropDownItems.Add("(nenhum com bateria)").Enabled = false; return; }
        foreach (var d in bt)
        {
            var dev = d;
            var it = new ToolStripMenuItem(d.Name + " — " + (d.Charging ? "carregando" : d.Percent + "%") + " (" + When(d.Updated) + ")");
            it.Checked = IsShown(d);
            it.Click += delegate
            {
                bool show = !IsShown(dev);
                btShown.Remove(dev.Id); btHidden.Remove(dev.Id);
                (show ? btShown : btHidden).Add(dev.Id);
                Save("BtShown", new List<string>(btShown).ToArray());
                Save("BtHidden", new List<string>(btHidden).ToArray());
                RefreshBt();
            };
            btMenu.DropDownItems.Add(it);
        }
    }

    static string When(DateTime t)
    {
        if (t == DateTime.MinValue) return "nunca";
        if (t.Date == DateTime.Today) return "hoje " + t.ToString("HH:mm");
        if (t.Date == DateTime.Today.AddDays(-1)) return "ontem " + t.ToString("HH:mm");
        return t.ToString("dd/MM HH:mm");
    }

    // ---------- mouse ----------

    void RefreshMouse()
    {
        if (busy) return;
        busy = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            MouseReading r = null; AjazzReading a = null; JblReading j = null;
            try { r = Mouse.Read(); } catch (Exception e) { LogError(e); r = new MouseReading(); }
            try { a = Ajazz.Read(); } catch (Exception e) { LogError(e); a = new AjazzReading(); }
            if (DateTime.Now >= jblNext) try { j = Jbl.Read(); } catch (Exception e) { LogError(e); j = new JblReading(); }
            if (j != null && j.Present && jblGameOnly) EnforceJblGame();
            try { ui.BeginInvoke((Action)delegate { OnMouse(r); OnAjazz(a); if (j != null) OnJbl(j); UpdateTrayVisibility(); UpdateFlyout(); busy = false; }); }
            catch { busy = false; }
        });
    }

    void OnMouse(MouseReading r)
    {
        mouseOnline = r.Ok;
        compxPresent = r.Present;
        if (r.Present) mouseName = r.Name;
        Update(r);
    }

    bool compxPresent;
    string mouseName = "Redragon M916 PRO";

    // O ícone do Redragon aparece se ele estiver conectado. Se nenhum outro dispositivo tiver ícone,
    // ele fica como ícone do app (com "?"), para o menu continuar acessível.
    void UpdateTrayVisibility()
    {
        bool others = ajazzTray.Visible || jblTray.Visible;
        foreach (var t in btTrays.Values) others |= t.Visible;
        mouseTray.Visible = compxPresent || mouseOnline || !others;
        if (!compxPresent && !mouseOnline && !others)
            SetIcon(mouseTray, Icons.Mouse("?", Color.Gray, false), "Nenhum mouse compatível encontrado");
    }

    // ---------- JBL Quantum 650 ----------

    NotifyIcon jblTray = new NotifyIcon();
    JblReading jbl;
    int jblLastPct = -1; DateTime jblLastTime, jblNext;
    bool jblWarned;
    Drain jblDrain = new Drain("jbl_q650", 5);

    // Lido a cada 30 s (15 s enquanto o headset está desligado, para notar logo quando ligar).
    void OnJbl(JblReading j)
    {
        jbl = j;
        jblNext = DateTime.Now.AddSeconds(j.Ok ? 30 : 15);
        jblDrain.Tick(j.Ok, DateTime.Now);
        if (!j.Present) { jblTray.Visible = false; return; }
        if (jblTray.ContextMenuStrip == null) Attach(jblTray);
        if (j.Ok)
        {
            jblDrain.Reading(j.Percent, j.Charging);
            if (!j.Charging) { jblLastPct = j.Percent; jblLastTime = j.Time; Save("JblLast", j.Percent + ";" + j.Time.Ticks); }
            SetIcon(jblTray, Icons.Bluetooth(j.Charging ? "" : j.Percent >= 100 ? "F" : j.Percent.ToString(),
                j.Charging ? Color.DeepSkyBlue : LevelColor(j.Percent), j.Charging), Jbl.Name + ": " + j.Percent + "%" + (j.Charging ? " carregando" : ""));
            if (j.Charging || j.Percent > 25) jblWarned = false;
            else if (j.Percent <= 20 && !jblWarned)
            {
                jblWarned = true;
                jblTray.ShowBalloonTip(8000, "Bateria do headset baixa", "Restam " + j.Percent + "%.", ToolTipIcon.Info);
            }
        }
        else
            SetIcon(jblTray, Icons.Bluetooth(jblLastPct >= 0 ? (jblLastPct >= 100 ? "F" : jblLastPct.ToString()) : "?", Color.Gray, false),
                Jbl.Name + ": desligado" + (jblLastPct >= 0 ? " (último: " + jblLastPct + "%)" : ""));
        jblTray.Visible = true;
    }

    static string DescribeJbl()
    {
        try
        {
            var j = Jbl.Read();
            return "JBL Quantum 650 (dongle 0ECB:2125): " + (j.Ok ? j.Percent + "% carregando=" + j.Charging :
                j.Present ? "dongle encontrado, headset sem resposta (desligado?)" : "não encontrado");
        }
        catch (Exception e) { return "JBL Quantum 650: erro " + e.Message; }
    }

    // ---------- AJAZZ ----------

    NotifyIcon ajazzTray = new NotifyIcon();
    AjazzReading ajazz;
    int ajazzLastPct = -1; DateTime ajazzLastTime;
    bool ajWarned20, ajWarned10;

    void OnAjazz(AjazzReading a)
    {
        ajazz = a;
        if (!a.Present) { ajazzTray.Visible = false; return; }
        if (ajazzTray.ContextMenuStrip == null) Attach(ajazzTray);
        string when = DateTime.Now.ToString("HH:mm:ss");
        if (a.Ok)
        {
            ajazzLastPct = a.Percent; ajazzLastTime = a.Time;
            Color c = a.Charging ? Color.DeepSkyBlue : a.Percent <= 15 ? Color.Red : a.Percent <= 30 ? Color.Orange : Color.LimeGreen;
            SetIcon(ajazzTray, Icons.Mouse(a.Percent >= 100 ? "F" : a.Percent.ToString(), c, a.Charging),
                "AJAZZ: " + a.Percent + "%" + (a.Charging ? " carregando" : "") + "\n" + (a.Wired ? "Cabo" : "Dongle 2.4G") + " · " + when);
            if (a.Charging || a.Percent > 25) ajWarned20 = ajWarned10 = false;
            else if (a.Percent <= 10 && !ajWarned10)
            {
                ajWarned10 = ajWarned20 = true;
                ajazzTray.ShowBalloonTip(10000, "Bateria do AJAZZ crítica", "Restam " + a.Percent + "%. Coloque o mouse para carregar.", ToolTipIcon.Warning);
            }
            else if (a.Percent <= 20 && !ajWarned20)
            {
                ajWarned20 = true;
                ajazzTray.ShowBalloonTip(8000, "Bateria do AJAZZ baixa", "Restam " + a.Percent + "%.", ToolTipIcon.Info);
            }
        }
        else
        {
            // Sem resposta: mouse dormindo ou desligado. Mostra o último valor, em cinza.
            string last = ajazzLastPct >= 0 ? ajazzLastPct.ToString() : "?";
            SetIcon(ajazzTray, Icons.Mouse(last, Color.Gray, false), "AJAZZ dormindo ou desligado" +
                (ajazzLastPct >= 0 ? " (último: " + ajazzLastPct + "%)" : ""));
        }
        ajazzTray.Visible = true;
    }

    void Update(MouseReading r)
    {
        mouseDrain.Tick(compxPresent, DateTime.Now);
        if (!r.Ok)
        {
            // Dongle no PC, mas o mouse não responde: está em repouso (ou desligado no botão).
            // O ícone continua com o último nível, que ainda vale; sem dongle, fica cinza.
            string old = mouseRealPct >= 0 ? " (último: " + mouseRealPct + "%)" : "";
            Color c = !r.Present || mouseRealPct < 0 ? Color.Gray : LevelColor(mouseRealPct);
            SetIcon(mouseTray, Icons.Mouse(mouseRealPct >= 0 ? (mouseRealPct >= 100 ? "F" : mouseRealPct.ToString()) : "?", c, false),
                (r.Present ? "Mouse em repouso" : "Mouse desconectado") + old);
            return;
        }
        // Abriu o app com o mouse já carregado no cabo: não precisa avisar.
        if (mouse == null && r.Charging && r.Percent >= 100) notifiedFull = true;
        mouse = r;
        string when = DateTime.Now.ToString("HH:mm:ss");

        if (!r.Charging) notifiedFull = false;
        mouseDrain.Reading(r.MilliVolts > 3000 && r.MilliVolts < 4500 ? AnnePro.VoltPct(r.MilliVolts / 1000.0) : r.Percent, r.Charging);
        if (r.Charging)
        {
            warned20 = warned10 = false;
            if (r.Percent >= 100)
            {
                SetIcon(mouseTray, Icons.Mouse("F", Color.DeepSkyBlue, false), "Mouse: carregado\n" + when);
                if (!notifiedFull)
                {
                    notifiedFull = true;
                    mouseTray.ShowBalloonTip(5000, "Mouse carregado", "A bateria chegou a 100%. Já pode tirar o cabo.", ToolTipIcon.Info);
                }
            }
            else
                SetIcon(mouseTray, Icons.Mouse(mouseRealPct >= 0 ? mouseRealPct.ToString() : "", Color.DeepSkyBlue, true),
                    "Mouse carregando" + (mouseRealPct >= 0 ? " (antes: " + mouseRealPct + "%)" : "") + "\n" + when);
            return;
        }

        mouseRealPct = r.Percent; mouseRealTime = r.Time;
        Save("MouseLastPct", r.Percent);
        Save("MouseLastTime", r.Time.Ticks.ToString());

        string rem = Drain.Text(mouseDrain.HoursLeft());
        SetIcon(mouseTray, Icons.Mouse(r.Percent >= 100 ? "F" : r.Percent.ToString(), LevelColor(r.Percent), false),
            "Mouse: " + r.Percent + "%" + (rem != null ? " · " + rem : "") + "\n" + (r.Wired ? "Cabo" : "Dongle 2.4G") + " · " + when);

        if (r.Percent > 25) { warned20 = warned10 = false; return; }
        if (r.Percent <= 10 && !warned10)
        {
            warned10 = warned20 = true;
            mouseTray.ShowBalloonTip(10000, "Bateria do mouse crítica", "Restam " + r.Percent + "%. Coloque o mouse para carregar.", ToolTipIcon.Warning);
        }
        else if (r.Percent <= 20 && !warned20)
        {
            warned20 = true;
            mouseTray.ShowBalloonTip(8000, "Bateria do mouse baixa", "Restam " + r.Percent + "%.", ToolTipIcon.Info);
        }
    }

    static Color LevelColor(int pct) { return pct <= 15 ? Color.Red : pct <= 30 ? Color.Orange : Color.LimeGreen; }

    // Texto da estimativa para o card (null enquanto carrega).
    static string Remaining(Drain d, int pct)
    {
        string t = Drain.Text(d.HoursLeft());
        if (t != null) return t + " restantes";
        if (pct < 0) return null;
        // Mostra quanto falta para a primeira estimativa (precisa de ~1 h de uso medido).
        double m = d.MeasuredHours;
        return m > 0 && m < 1 ? "medindo a duração · falta ~" + Math.Max(5, (int)Math.Ceiling((1 - m) * 12) * 5) + " min" : "medindo a duração";
    }

    // ---------- detalhes ----------

    // Painel que abre ao clicar no ícone: um cartão por dispositivo.
    Flyout flyout;
    DateTime flyoutClosed;

    void ShowDetails()
    {
        if (flyout != null && !flyout.IsDisposed) { flyout.Close(); return; }
        if ((DateTime.Now - flyoutClosed).TotalMilliseconds < 300) return; // o clique que fechou o painel
        flyout = new Flyout();
        flyout.SettingsClicked += delegate { flyout.Close(); OpenSettings(); };
        flyout.RefreshClicked += delegate { RefreshMouse(); RefreshBt(); };
        flyout.MoreClicked += delegate
        {
            var at = Cursor.Position; flyout.Close();
            menu.Show(at, ToolStripDropDownDirection.AboveLeft);
        };
        flyout.FormClosed += delegate { flyoutClosed = DateTime.Now; };
        UpdateFlyout();
        flyout.Show();
    }

    void UpdateFlyout()
    {
        if (flyout == null || flyout.IsDisposed) return;
        flyout.SetCards(BuildCards(), "Atualiza a cada " + (timer.Interval / 1000 < 60 ? timer.Interval / 1000 + " s" : timer.Interval / 60000 + " min") +
            (mouse != null ? " · última leitura " + mouse.Time.ToString("HH:mm:ss") : ""));
    }

    List<DeviceCard> BuildCards()
    {
        var list = new List<DeviceCard>();
        var m = new DeviceCard { Glyph = "", Name = mouseName };
        string lastSeen = mouseRealTime != DateTime.MinValue ? "Última leitura " + When(mouseRealTime) : "";
        if (!compxPresent && !mouseOnline)
        {
            // Dongle fora do PC: mostra o último nível, em cinza.
            m.State = DeviceCard.Offline; m.Percent = mouseRealPct; m.Stale = true;
            m.Status = "dongle fora do PC";
            m.Detail = lastSeen;
        }
        else if (mouse == null || !mouseOnline)
        {
            // O mouse dorme sozinho depois de um tempo parado e acorda quando mexe.
            m.State = DeviceCard.Asleep; m.Percent = mouseRealPct;
            m.Status = Remaining(mouseDrain, mouseRealPct) ?? "mexa o mouse para acordar";
            m.Detail = lastSeen.Length > 0 ? lastSeen + "  ·  acorda ao mexer" : "Mexa o mouse para ele acordar";
        }
        else
        {
            m.State = DeviceCard.Connected;
            m.Charging = mouse.Charging;
            if (mouse.Charging)
            {
                m.Percent = mouse.Percent >= 100 ? 100 : mouseRealPct;
                m.Status = mouse.Percent >= 100 ? "Carregado" : "Carregando" + (mouseRealPct >= 0 ? " · antes do cabo " + mouseRealPct + "%" : "");
            }
            else
            {
                m.Percent = mouse.Percent;
                m.Status = Remaining(mouseDrain, mouse.Percent);
            }
            var parts = new List<string> { mouse.Wired ? "Cabo USB" : "Dongle 2.4G" };
            if (mouse.PollingHz > 0) parts.Add(mouse.PollingHz + " Hz");
            if (mouse.DpiLevels > 0) parts.Add("DPI " + mouse.DpiLevel + "/" + mouse.DpiLevels);
            parts.Add((mouse.MilliVolts / 1000.0).ToString("0.00") + " V");
            m.Detail = string.Join("  ·  ", parts.ToArray());
        }
        if (compxPresent || mouseOnline || mouseRealPct >= 0) list.Add(m);

        if (ajazz != null && ajazz.Present)
        {
            var a = new DeviceCard { Glyph = "", Name = "AJAZZ (AJ139 / AJ159 / AJ179)" };
            if (ajazz.Ok)
            {
                a.State = DeviceCard.Connected;
                a.Percent = ajazz.Percent; a.Charging = ajazz.Charging;
                a.Status = ajazz.Charging ? "Carregando" : "";
                a.Detail = (ajazz.Wired ? "Cabo USB" : "Dongle 2.4G") + "  ·  leitura " + ajazz.Time.ToString("HH:mm:ss");
            }
            else
            {
                a.State = DeviceCard.Asleep; a.Percent = ajazzLastPct;
                a.Status = "mexa o mouse para acordar";
                a.Detail = ajazzLastPct >= 0 ? "Último nível: " + ajazzLastPct + "% às " + ajazzLastTime.ToString("HH:mm") : "Mexa o mouse para ele acordar";
            }
            list.Add(a);
        }

        if (jbl != null && jbl.Present)
        {
            var h = new DeviceCard { Glyph = "\uE7F6", Name = Jbl.Name };
            if (jbl.Ok)
            {
                h.State = DeviceCard.Connected; h.Percent = jbl.Percent; h.Charging = jbl.Charging;
                h.Status = jbl.Charging ? "Carregando" : Remaining(jblDrain, jbl.Percent);
                h.Detail = "Dongle 2.4G  ·  leitura " + jbl.Time.ToString("HH:mm:ss");
            }
            else
            {
                h.State = DeviceCard.Offline; h.Percent = jblLastPct; h.Stale = true;
                h.Status = "headset desligado";
                h.Detail = jblLastPct >= 0 ? "Última leitura " + When(jblLastTime) : "Ligue o headset";
            }
            list.Add(h);
        }

        foreach (var d in bt)
        {
            if (!IsShown(d)) continue;
            string cat = (d.Category + " " + d.Name).ToLowerInvariant();
            var c = new DeviceCard
            {
                Name = d.Name, Percent = d.Percent, Charging = d.Charging,
                Stale = !d.Connected,
                Glyph = cat.Contains("keyboard") || d.Name == "AP2" ? "" :
                        cat.Contains("gam") || cat.Contains("controller") || cat.Contains("8bitdo") ? "" :
                        cat.Contains("audio") || cat.Contains("head") || cat.Contains("buds") ? "" : "",
            };
            bool isAnne = IsAnne(d);
            c.State = !d.Connected ? DeviceCard.Offline : isAnne && anneSilent ? DeviceCard.Asleep : DeviceCard.Connected;
            if (d.Charging) c.Status = "Carregando";
            else if (!d.Connected) c.Status = "Bluetooth";
            else
            {
                // Estimativa: para o Anne Pro 2 sempre (a bateria vem dele); para os outros, só quando já mediu.
                string rem = Remaining(DrainOf(d), d.Percent);
                c.Status = isAnne ? rem : rem != null && rem.StartsWith("~") ? rem : "Bluetooth";
            }
            var parts = new List<string> { isAnne ? When(d.Updated) : (d.Connected ? "Atualizado " : "Última leitura ") + When(d.Updated) };
            if (isAnne)
            {
                if (anne.MilliVolts > 0 && d.Connected) parts.Add((anne.MilliVolts / 1000.0).ToString("0.00") + " V");
                if (anne.KeyFw != null) parts.Add("fw " + anne.KeyFw);
                if (anne.Hours >= 0) parts.Add(anne.Hours.ToString("N0", CultureInfo.GetCultureInfo("pt-BR")) + " h ligado");
            }
            c.Detail = string.Join("  ·  ", parts.ToArray());
            list.Add(c);
        }
        return list;
    }

    static void SetIcon(NotifyIcon tray, Icon icon, string tip)
    {
        Icon old = tray.Icon;
        tray.Icon = icon;
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip; // limite do Windows Forms
        if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    // ---------- configurações ----------

    void SetInterval(int sec)
    {
        timer.Interval = sec * 1000;
        timer.Stop(); timer.Start();
        foreach (var it in intervalItems) it.Checked = (int)it.Tag == sec;
        Save("IntervalSeconds", sec);
    }

    static void Save(string name, object value)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(CfgKey)) k.SetValue(name, value); } catch { }
    }

    static object Load(string name)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(CfgKey)) return k == null ? null : k.GetValue(name);
    }

    void LoadSaved()
    {
        object v = Load("MouseLastPct"); if (v is int) mouseRealPct = (int)v;
        mouseRealTime = Ticks(Load("MouseLastTime"));
        string[] jl = (Load("JblLast") as string ?? "").Split(';');
        int jp;
        if (jl.Length == 2 && int.TryParse(jl[0], out jp)) { jblLastPct = jp; jblLastTime = Ticks(jl[1]); }
        // Última bateria lida do Anne Pro 2: "mac;%;mV;ticks". Vale enquanto ele está desconectado.
        string[] a = (Load("AnneLast") as string ?? "").Split(';');
        int pct, mv;
        if (a.Length == 4 && int.TryParse(a[1], out pct) && int.TryParse(a[2], out mv))
            anne = new AnneInfo { Mac = a[0], Percent = pct, MilliVolts = mv, BatteryTime = Ticks(a[3]), Time = Ticks(a[3]) };
        btShown = new HashSet<string>(Load("BtShown") as string[] ?? new string[0]);
        btHidden = new HashSet<string>(Load("BtHidden") as string[] ?? new string[0]);
    }

    static DateTime Ticks(object v)
    {
        long t;
        return v != null && long.TryParse(v.ToString(), out t) && t > 0 && t < DateTime.MaxValue.Ticks ? new DateTime(t) : DateTime.MinValue;
    }

    static int LoadInterval()
    {
        object v = Load("IntervalSeconds");
        int s = v is int ? (int)v : 10;
        return Array.IndexOf(Intervals, s) >= 0 ? s : 10;
    }

    static bool IsStartupEnabled()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue(AppName) != null;
    }

    void ToggleJblGame()
    {
        jblGameOnly = !jblGameOnly;
        Save("JblGameOnly", jblGameOnly ? 1 : 0);
        jblGameItem.Checked = jblGameOnly;
        if (jblGameOnly) ThreadPool.QueueUserWorkItem(delegate { EnforceJblGame(); });
    }

    // Chamado fora da thread da interface.
    void EnforceJblGame()
    {
        try { AudioRoute.ForceJblGame(); } catch (Exception e) { LogError(e); }
    }

    void ToggleStartup()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (IsStartupEnabled()) k.DeleteValue(AppName, false);
            else k.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
        }
        startupItem.Checked = IsStartupEnabled();
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--test")
        {
            MouseReading r = Mouse.Read();
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "teste.txt"), r.Ok
                ? r.Percent + "% carregando=" + r.Charging + " " + r.MilliVolts + "mV cabo=" + r.Wired +
                  " polling=" + r.PollingHz + " dpi=" + r.DpiLevel + "/" + r.DpiLevels
                : "sem leitura");
            foreach (var d in Bluetooth.List())
                File.AppendAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "teste.txt"),
                    "\r\nBT " + d.Name + " " + d.Percent + "% carregando=" + d.Charging + " conectado=" + d.Connected + " atualizado=" + d.Updated.ToString("dd/MM HH:mm") + " cat=" + d.Category);
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "teste.txt"), "\r\n" + DescribeAnne() + "\r\n" + DescribeJbl());
            return;
        }
        if (args.Length > 1 && args[0] == "--icons") { Icons.Preview(args[1]); return; }
        if (args.Length > 1 && args[0] == "--preview")
        {
            // Desenha o painel e a janela de configuração em PNG, para conferir o visual.
            var cards = new List<DeviceCard> {
                new DeviceCard { Glyph = "", Name = "Redragon M916 PRO", Percent = 82, State = DeviceCard.Connected, Status = "~31 h restantes", Detail = "Dongle 2.4G  ·  1000 Hz  ·  DPI 3/5  ·  4.02 V" },
                new DeviceCard { Glyph = "", Name = "AnnePro2", Percent = 94, State = DeviceCard.Asleep, Status = "~5 dias restantes", Detail = "hoje 16:52  ·  4.06 V  ·  fw 2.36  ·  12.529 h ligado" },
                new DeviceCard { Glyph = "", Name = "8BitDo Ultimate 2C Wireless", Percent = 55, Stale = true, State = DeviceCard.Offline, Status = "Bluetooth", Detail = "Última leitura hoje 13:33" },
                new DeviceCard { Glyph = "", Name = "Mouse carregando (exemplo)", Percent = 65, Charging = true, Status = "Carregando · antes do cabo 65%", Detail = "Cabo USB  ·  1000 Hz" } };
            Action<Form, string> snap = (f, name) =>
            {
                f.StartPosition = FormStartPosition.Manual;
                f.Show(); f.Location = new Point(-5000, 0); Application.DoEvents(); Thread.Sleep(300); Application.DoEvents();
                using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(args[1] + name); }
            };
            var fl = new Flyout(); fl.SetCards(cards, "Atualiza a cada 10 s · última leitura 17:58:02");
            snap(fl, "-painel.png");
            var st = Mouse.With(m => MouseSettings.Read(m)) ?? new MouseSettings();
            snap(new SettingsWindow(st), "-config.png");
            return;
        }
        if (args.Length > 0 && args[0] == "--settings")
        {
            var s = Mouse.With(m => MouseSettings.Read(m));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "teste.txt"),
                s == null ? "sem leitura" : s.Serialize() + " | todos: " + string.Join(",", Array.ConvertAll(s.Dpi, x => x.ToString())));
            return;
        }
        if (args.Length > 1 && args[0] == "--make-icon") { Icons.WriteAppIcon(args[1]); return; }
        if (args.Length > 1 && args[0] == "--diag") { File.WriteAllText(args[1], BuildDiagnostics(), Encoding.UTF8); return; }
        if (args.Length > 1 && args[0] == "--selftest") { File.WriteAllText(args[1], SelfTest()); return; }
        bool isNew;
        using (new Mutex(true, AppName, out isNew))
        {
            if (!isNew)
            {
                // Já está rodando: pede para a cópia aberta mostrar o painel.
                try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); } catch { }
                return;
            }
            // Erro inesperado: registra em erros.log e segue funcionando, sem janela de erro.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => LogError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => { var ex = e.ExceptionObject as Exception; if (ex != null) LogError(ex); };
            Application.EnableVisualStyles();
            Application.Run(new App());
        }
    }
}

// ======================= Ícones =======================

static class Icons
{
    // Número da bateria; carregando = raio. Mouse: barra embaixo. Bluetooth: barra em cima.
    public static Icon Mouse(string text, Color color, bool charging) { return Make(Draw(text, color, charging, false)); }
    public static Icon Bluetooth(string text, Color color, bool charging) { return Make(Draw(text, color, charging, true)); }

    static Icon Make(Bitmap bmp) { using (bmp) return Icon.FromHandle(bmp.GetHicon()); }

    // Ícone do .exe: quadrado arredondado azul com um mouse e uma barra de bateria.
    static Bitmap AppIcon(int s)
    {
        var bmp = new Bitmap(s, s);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            var r = new RectangleF(s * 0.04f, s * 0.04f, s * 0.92f, s * 0.92f);
            using (var path = Theme.Round(r, s * 0.22f))
            using (var grad = new LinearGradientBrush(r, Color.FromArgb(0, 120, 212), Color.FromArgb(0, 70, 160), 90f))
                g.FillPath(grad, path);
            // Corpo do mouse
            var body = new RectangleF(s * 0.30f, s * 0.14f, s * 0.40f, s * 0.56f);
            using (var path = Theme.Round(body, s * 0.20f)) using (var w = new SolidBrush(Color.White)) g.FillPath(w, path);
            using (var pen = new Pen(Color.FromArgb(0, 95, 190), Math.Max(1, s * 0.035f)))
            {
                g.DrawLine(pen, s * 0.50f, s * 0.15f, s * 0.50f, s * 0.36f);
                g.DrawLine(pen, s * 0.31f, s * 0.36f, s * 0.69f, s * 0.36f);
            }
            // Barra de bateria embaixo
            var track = new RectangleF(s * 0.20f, s * 0.77f, s * 0.60f, Math.Max(2, s * 0.09f));
            using (var path = Theme.Round(track, track.Height / 2)) using (var b = new SolidBrush(Color.FromArgb(90, 255, 255, 255))) g.FillPath(b, path);
            using (var path = Theme.Round(new RectangleF(track.X, track.Y, track.Width * 0.72f, track.Height), track.Height / 2))
            using (var b = new SolidBrush(Color.FromArgb(76, 215, 110))) g.FillPath(b, path);
        }
        return bmp;
    }

    // Grava um .ico com vários tamanhos (PNG dentro do ICO, aceito desde o Windows Vista).
    public static void WriteAppIcon(string file)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
        var pngs = new List<byte[]>();
        foreach (int s in sizes)
            using (var bmp = AppIcon(s)) using (var ms = new MemoryStream()) { bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png); pngs.Add(ms.ToArray()); }
        using (var fs = File.Create(file))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(pngs[i].Length); w.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }
    }

    static Bitmap Draw(string text, Color color, bool charging, bool barTop)
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        using (var brush = new SolidBrush(color))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            float top = barTop ? 4 : 0, bottom = barTop ? 32 : 28;
            g.FillRectangle(brush, 2, barTop ? 1 : 28, 28, 3);

            if (charging)
            {
                // Raio de carregando; se tiver o último valor, ele aparece pequeno ao lado.
                float x = text.Length > 0 ? 0 : 8;
                g.FillPolygon(brush, new[] {
                    new PointF(x + 10, top), new PointF(x + 2, top + (bottom - top) * 0.58f), new PointF(x + 8, top + (bottom - top) * 0.58f),
                    new PointF(x + 5, bottom), new PointF(x + 15, top + (bottom - top) * 0.38f), new PointF(x + 9, top + (bottom - top) * 0.38f),
                    new PointF(x + 13, top) });
                if (text.Length > 0)
                    using (var f = new Font("Segoe UI", text.Length >= 3 ? 9 : 13, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(text, f, brush, new RectangleF(13, top, 20, bottom - top), sf);
            }
            else
            {
                float size = text.Length >= 3 ? 13 : text.Length == 2 ? 19 : 22;
                using (var f = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(text.Length > 0 ? text : "–", f, brush, new RectangleF(-2, top, 36, bottom - top), sf);
            }
        }
        return bmp;
    }

    // Gera um PNG com todos os estados dos ícones, para conferir o desenho.
    public static void Preview(string file)
    {
        var states = new List<Bitmap> {
            Draw("70", Color.LimeGreen, false, false), Draw("25", Color.Orange, false, false), Draw("8", Color.Red, false, false),
            Draw("70", Color.DeepSkyBlue, true, false), Draw("", Color.DeepSkyBlue, true, false), Draw("F", Color.DeepSkyBlue, false, false),
            Draw("?", Color.Gray, false, false),
            Draw("F", Color.LimeGreen, false, true), Draw("18", Color.Orange, false, true), Draw("", Color.DeepSkyBlue, true, true),
            Draw("6", Color.Gray, false, true) };
        using (var sheet = new Bitmap(states.Count * 40 + 8, 48))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(32, 32, 32));
            for (int i = 0; i < states.Count; i++) { g.DrawImage(states[i], 8 + i * 40, 8, 32, 32); states[i].Dispose(); }
            sheet.Save(file);
        }
    }
}
