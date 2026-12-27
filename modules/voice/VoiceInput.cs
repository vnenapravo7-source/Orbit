using System;
using System.Windows.Forms;
using System.Linq;
using System.Drawing;
using System.Text;
using System.Runtime.InteropServices;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

sealed class VoiceInput : Stream
{
    internal sealed class Endpoint
    {
        public string Id, Name;
        public uint WinId;
        public bool Processed {get{return Id.StartsWith("in:",StringComparison.Ordinal);}}
        public override string ToString() { return Name; }
    }
    static Process Launch(string arguments)
    {
        string exe = Environment.GetEnvironmentVariable("ORBIT_AUDIO");
        string digest = Environment.GetEnvironmentVariable("ORBIT_AUDIO_SHA256");
        string expected = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "audio.exe");
        if (String.IsNullOrEmpty(exe) || !String.Equals(Path.GetFullPath(exe), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Недоступен модуль звука.");
        using (var file = new FileStream(expected, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = SHA256.Create())
        {
            string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            if (!String.Equals(hash, digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Контрольная сумма модуля звука не совпадает.");
            return Process.Start(new ProcessStartInfo(expected, arguments) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
            });
        }
    }
    internal static Endpoint[] Devices(System.Threading.CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        using (var proc = Launch(@"""{\""key\"":\""\"",\""action\"":\""\"",\""value\"":0}"""))
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                proc.StandardInput.Close();
                var read = Task.Run(() => {
                    using (var reader = new StreamReader(proc.StandardOutput.BaseStream, Encoding.UTF8))
                    {
                        char[] data = new char[1048577];
                        int n = reader.ReadBlock(data, 0, data.Length);
                        if (n == data.Length) throw new IOException("Слишком большой список входов.");
                        return new string(data, 0, n);
                    }
                });
                if (!read.Wait(8000,stop) || !proc.WaitForExit(500)) throw new TimeoutException("Входы не ответили.");
                stop.ThrowIfCancellationRequested();
                return Parse(read.Result);
            }
            finally
            {
                if(!proc.HasExited)
                {
                    try{proc.Kill();}
                    catch(InvalidOperationException){if(!proc.HasExited)throw;}
                    if(!proc.WaitForExit(500))throw new TimeoutException("Не завершён поиск микрофонов.");
                }
            }
        }
    }
    internal static Endpoint[] Parse(string data)
    {
        var result = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(data);
        object rows;
        if (result == null || !result.TryGetValue("Ok", out rows) || !(rows is System.Collections.IEnumerable))
            throw new IOException("Не удалось получить список входов sTools.");
        var inputs = new List<Endpoint>();
        foreach (var row in ((System.Collections.IEnumerable)rows).OfType<System.Collections.IList>())
        {
            if (row.Count < 2) continue;
            var id = row[0] as string;
            if (id == null || !id.StartsWith("in:", StringComparison.Ordinal) || id.Length <= 3 ||
                id.Contains('"') || id.EndsWith("\\") || id.Any(Char.IsControl)) continue;
            inputs.Add(new Endpoint { Id = id, Name = "sTools · " + row[1] });
        }
        return inputs.ToArray();
    }
    readonly Process process;
    readonly Stream pcm;
    long pos;
    bool disposed;
    volatile bool requested;
    internal volatile bool Failed;
    internal VoiceInput(string key, int noise)
    {
        if(key==null || !key.StartsWith("in:",StringComparison.Ordinal) || key.Length<=3 ||
           key.Contains('"') || key.EndsWith("\\") || key.Any(Char.IsControl) || noise<0 || noise>100)
            throw new InvalidDataException("Проверьте выбранный вход.");
        process = Launch("voice \"" + key + "\" " + noise);
        pcm = process.StandardOutput.BaseStream;
    }
    internal void Finish()
    {
        if (requested) return;
        requested = true;
        try { process.StandardInput.Close(); }
        finally
        {
            if (!process.WaitForExit(350)) { process.Kill(); process.WaitForExit(500); }
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            try { Finish(); }
            finally { pcm.Dispose(); process.Dispose(); }
        }
        base.Dispose(disposing);
    }
    // Speech's IStream adapter queries Length and Position even for live PCM.
    public override long Length { get { return Int64.MaxValue; } }
    public override long Position { get { return pos; } set { Seek(value, SeekOrigin.Begin); } }
    public override bool CanRead { get { return true; } }
    public override bool CanWrite { get { return false; } }
    public override bool CanSeek { get { return false; } }
    public override long Seek(long offset, SeekOrigin origin)
    {
        if ((origin == SeekOrigin.Current && offset == 0) || (origin == SeekOrigin.Begin && offset == pos))
            return pos;
        throw new NotSupportedException();
    }
    public override void Flush() { }
    public override void SetLength(long value) { throw new NotSupportedException(); }
    public override void Write(byte[] data, int offset, int count) { throw new NotSupportedException(); }
    public override int Read(byte[] data, int offset, int count)
    {
        int n = 0;
        while (n < count)
        {
            int read = pcm.Read(data, offset + n, count - n);
            if (read == 0) { if (!requested) Failed = true; break; }
            n += read;
        }
        pos += n;
        return n;
    }
}
