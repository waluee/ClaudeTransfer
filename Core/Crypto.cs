using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeTransfer.Core
{
    /// <summary>Нужен ключ или введён неверный.</summary>
    public class KeyException : Exception { public KeyException(string m) : base(m) { } }

    /// <summary>
    /// Ключ переноса: 160 случайных бит, записанных буквами и цифрами без похожих символов.
    /// Ключ полностью случайный, поэтому замедлять подбор, как для паролей, не требуется.
    /// </summary>
    public static class TransferKey
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // Crockford Base32: нет I, L, O, U
        const int Chars = 32;

        public static string Generate()
        {
            var b = new byte[Chars];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            var s = new string(b.Select(x => Alphabet[x & 31]).ToArray());
            return string.Join("-", Enumerable.Range(0, Chars / 4).Select(i => s.Substring(i * 4, 4)));
        }

        /// <summary>Принимает ключ с любыми пробелами, дефисами и регистром.</summary>
        internal static byte[] Parse(string key)
        {
            var s = new string((key ?? "").ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '–' && c != '—').ToArray())
                .Replace('O', '0').Replace('I', '1').Replace('L', '1');
            if (s.Length != Chars || s.Any(c => Alphabet.IndexOf(c) < 0))
                throw new KeyException("Ключ должен состоять из 32 букв и цифр: 8 групп по 4 символа.");
            return Encoding.ASCII.GetBytes(s);
        }
    }

    /// <summary>
    /// Зашифрованный файл: заголовок (метка, соль, проверка ключа) и блоки по 64 КБ.
    /// Каждый блок: AES-256-CBC со своим IV и HMAC-SHA256 от номера блока, признака последнего, IV и шифротекста.
    /// Поэтому подмена, перестановка и обрезка файла обнаруживаются.
    /// </summary>
    static class Format
    {
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("CTENC1\r\n");
        public const int Salt = 32, Check = 32, Plain = 65536, Iv = 16, Mac = 32, Block = Iv + Plain + 16 + Mac;
        public static int Header => Magic.Length + Salt + Check;

        public static byte[] Derive(byte[] key, byte[] salt, string use)
        {
            using (var h = new HMACSHA256(key)) return h.ComputeHash(salt.Concat(Encoding.ASCII.GetBytes(use)).ToArray());
        }
        public static byte[] Sign(HMACSHA256 h, long index, bool last, byte[] buf, int count)
        {
            h.Initialize();
            var head = BitConverter.GetBytes(index).Concat(new[] { (byte)(last ? 1 : 0) }).ToArray();
            h.TransformBlock(head, 0, head.Length, null, 0);
            h.TransformFinalBlock(buf, 0, count);
            return h.Hash;
        }
        public static bool Same(byte[] a, byte[] b, int offset)
        {
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[offset + i];
            return d == 0;
        }
        public static Aes NewAes(byte[] key)
        {
            var a = Aes.Create();
            a.KeySize = 256; a.Mode = CipherMode.CBC; a.Padding = PaddingMode.PKCS7; a.Key = key;
            return a;
        }
        public static int Fill(Stream s, byte[] b, int count)
        {
            int n = 0, k;
            while (n < count && (k = s.Read(b, n, count - n)) > 0) n += k;
            return n;
        }
    }

    /// <summary>Шифрует на лету: открытые данные на диск не попадают.</summary>
    public sealed class EncryptStream : Stream
    {
        readonly Stream output;
        readonly Aes aes; readonly HMACSHA256 mac;
        readonly byte[] buf = new byte[Format.Plain];
        int used; long index, total; bool closed;

        public EncryptStream(Stream output, string key)
        {
            this.output = output;
            var k = TransferKey.Parse(key);
            var salt = new byte[Format.Salt];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(salt);
            aes = Format.NewAes(Format.Derive(k, salt, "encrypt"));
            mac = new HMACSHA256(Format.Derive(k, salt, "sign"));
            output.Write(Format.Magic, 0, Format.Magic.Length);
            output.Write(salt, 0, salt.Length);
            output.Write(Format.Derive(k, salt, "check"), 0, Format.Check);
        }

        public override void Write(byte[] b, int o, int n)
        {
            total += n;
            while (n > 0)
            {
                if (used == buf.Length) Put(false);
                int k = Math.Min(n, buf.Length - used);
                Buffer.BlockCopy(b, o, buf, used, k);
                used += k; o += k; n -= k;
            }
        }

        void Put(bool last)
        {
            aes.GenerateIV();
            using (var e = aes.CreateEncryptor())
            {
                var c = e.TransformFinalBlock(buf, 0, used);
                var block = new byte[Format.Iv + c.Length];
                Buffer.BlockCopy(aes.IV, 0, block, 0, Format.Iv);
                Buffer.BlockCopy(c, 0, block, Format.Iv, c.Length);
                output.Write(block, 0, block.Length);
                output.Write(Format.Sign(mac, index++, last, block, block.Length), 0, Format.Mac);
            }
            used = 0;
        }

        /// <summary>Пишет последний блок. Без этого вызова файл считается обрезанным.</summary>
        public void Complete() { if (closed) return; closed = true; Put(true); output.Flush(); }

        protected override void Dispose(bool d) { if (d) { aes.Dispose(); mac.Dispose(); Array.Clear(buf, 0, buf.Length); } base.Dispose(d); }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => total;
        public override long Position { get => total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int n) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    /// <summary>Читает зашифрованный файл с произвольного места, расшифровывая нужные блоки в памяти.</summary>
    public sealed class DecryptStream : Stream
    {
        readonly Stream input;
        readonly Aes aes; readonly HMACSHA256 mac;
        readonly long blocks, length;
        byte[] current = new byte[0]; long loaded = -1, pos;

        public static bool IsEncrypted(Stream s)
        {
            var b = new byte[Format.Magic.Length];
            s.Position = 0;
            bool r = Format.Fill(s, b, b.Length) == b.Length && b.SequenceEqual(Format.Magic);
            s.Position = 0;
            return r;
        }

        public DecryptStream(Stream input, string key)
        {
            this.input = input;
            var k = TransferKey.Parse(key);
            var head = new byte[Format.Header];
            input.Position = 0;
            if (Format.Fill(input, head, head.Length) < head.Length) throw new InvalidDataException("Файл повреждён или скачан не полностью.");
            var salt = head.Skip(Format.Magic.Length).Take(Format.Salt).ToArray();
            if (!Format.Same(Format.Derive(k, salt, "check"), head, Format.Magic.Length + Format.Salt)) throw new KeyException("Этот ключ не подходит к файлу.");
            aes = Format.NewAes(Format.Derive(k, salt, "encrypt"));
            mac = new HMACSHA256(Format.Derive(k, salt, "sign"));
            long body = input.Length - Format.Header;
            blocks = (body + Format.Block - 1) / Format.Block;
            if (blocks <= 0) throw new InvalidDataException("Файл повреждён или скачан не полностью.");
            Load(blocks - 1); // последний блок сразу показывает, что файл не обрезан
            length = (blocks - 1) * Format.Plain + current.Length;
        }

        void Load(long i)
        {
            if (loaded == i) return;
            long at = Format.Header + i * Format.Block;
            int size = (int)Math.Min(Format.Block, input.Length - at);
            var b = new byte[size];
            input.Position = at;
            int data = size - Format.Mac;
            if (Format.Fill(input, b, size) < size || data < Format.Iv + 16 || (data - Format.Iv) % 16 != 0 || !Format.Same(Format.Sign(mac, i, i == blocks - 1, b, data), b, data))
                throw new InvalidDataException("Файл повреждён или скачан не полностью.");
            using (var d = aes.CreateDecryptor(aes.Key, b.Take(Format.Iv).ToArray())) current = d.TransformFinalBlock(b, Format.Iv, data - Format.Iv);
            loaded = i;
        }

        public override int Read(byte[] b, int o, int n)
        {
            if (pos >= length || n == 0) return 0;
            Load(pos / Format.Plain);
            int from = (int)(pos % Format.Plain), k = Math.Min(n, current.Length - from);
            Buffer.BlockCopy(current, from, b, o, k);
            pos += k;
            return k;
        }
        public override long Seek(long o, SeekOrigin s) => Position = s == SeekOrigin.Begin ? o : s == SeekOrigin.Current ? pos + o : length + o;
        public override long Position { get => pos; set { if (value < 0) throw new IOException("Недопустимая позиция"); pos = value; } }
        public override long Length => length;
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override void Flush() { }
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool d) { if (d) { aes?.Dispose(); mac?.Dispose(); } base.Dispose(d); }
    }
}
