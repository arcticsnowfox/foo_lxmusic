using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LxMusic.Bridge.Online
{
    /// <summary>
    /// Bridges the MIT-licensed Temari Rust library shipped under
    /// bridge/Native/temari. The DLL is embedded so component packages still
    /// contain only the bridge executable and configuration file.
    /// </summary>
    internal sealed class TemariTemplate : IDisposable
    {
        private IntPtr _handle;

        internal TemariTemplate(string json)
        {
            var native = TemariNative.Load();
            var bytes = Encoding.UTF8.GetBytes(json ?? string.Empty);
            var input = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, input, bytes.Length);
                _handle = native.Create(input, new UIntPtr((uint)bytes.Length));
            }
            finally { Marshal.FreeHGlobal(input); }
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("Temari 密钥模板无效");
        }

        internal byte[] Decrypt(byte[] cipher)
        {
            if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(TemariTemplate));
            if (cipher == null) throw new ArgumentNullException(nameof(cipher));
            if (cipher.Length == 0) return Array.Empty<byte>();
            var native = TemariNative.Load();
            var input = Marshal.AllocHGlobal(cipher.Length);
            var output = Marshal.AllocHGlobal(cipher.Length);
            try
            {
                Marshal.Copy(cipher, 0, input, cipher.Length);
                var written = native.Decrypt(_handle, input, new UIntPtr((uint)cipher.Length), output);
                if (written.ToUInt64() != (ulong)cipher.Length) throw new InvalidOperationException("Temari 样本解密长度不符");
                var result = new byte[cipher.Length];
                Marshal.Copy(output, result, 0, result.Length);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(input);
                Marshal.FreeHGlobal(output);
            }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            TemariNative.Load().Destroy(_handle);
            _handle = IntPtr.Zero;
        }
    }

    internal sealed class TemariNative
    {
        private static readonly object Sync = new object();
        private static TemariNative _loaded;
        private readonly IntPtr _module;
        private readonly CreateDelegate _create;
        private readonly DecryptDelegate _decrypt;
        private readonly DestroyDelegate _destroy;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr CreateDelegate(IntPtr json, UIntPtr length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate UIntPtr DecryptDelegate(IntPtr template, IntPtr sample, UIntPtr length, IntPtr output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DestroyDelegate(IntPtr template);

        private TemariNative(string path)
        {
            _module = LoadLibraryW(path);
            if (_module == IntPtr.Zero) throw new InvalidOperationException("无法加载 Temari 解密组件");
            _create = Get<CreateDelegate>("tmpl_from_json");
            _decrypt = Get<DecryptDelegate>("decrypt_sample_ffi");
            _destroy = Get<DestroyDelegate>("tmpl_destroy");
        }

        internal IntPtr Create(IntPtr json, UIntPtr length) => _create(json, length);
        internal UIntPtr Decrypt(IntPtr template, IntPtr sample, UIntPtr length, IntPtr output) =>
            _decrypt(template, sample, length, output);
        internal void Destroy(IntPtr template) => _destroy(template);

        internal static TemariNative Load()
        {
            lock (Sync)
            {
                if (_loaded != null) return _loaded;
                if (!Environment.Is64BitProcess)
                    throw new InvalidOperationException("Apple Music 完整播放需要 64 位桥接进程");
                var path = EnsureDll();
                _loaded = new TemariNative(path);
                return _loaded;
            }
        }

        private T Get<T>(string name) where T : class
        {
            var address = GetProcAddress(_module, name);
            if (address == IntPtr.Zero) throw new EntryPointNotFoundException(name);
            return Marshal.GetDelegateForFunctionPointer<T>(address);
        }

        private static string EnsureDll()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var resource = assembly.GetManifestResourceStream("LxMusic.Native.temari.dll"))
            {
                if (resource == null) throw new FileNotFoundException("桥接程序缺少 Temari 解密组件");
                using (var hash = SHA256.Create())
                {
                    var bytes = ReadAll(resource);
                    var digest = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                    var directory = LxMusic.Bridge.AppPaths.File("native");
                    Directory.CreateDirectory(directory);
                    var path = Path.Combine(directory, "temari-" + digest.Substring(0, 16) + ".dll");
                    if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length)
                        File.WriteAllBytes(path, bytes);
                    return path;
                }
            }
        }

        private static byte[] ReadAll(Stream stream)
        {
            using (var output = new MemoryStream())
            {
                stream.CopyTo(output);
                return output.ToArray();
            }
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
    }
}
