using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace MSCCoop;

// A world token travels inside the exact native save and is independent of
// changing save bytes, names, timestamps, profile slots or filesystem paths.
static class WorldIdentity
{
    public const string FileName = "defaultES2File.txt";
    public const string Tag = "SATCOOP_WORLD_ID";
    const long MaxSaveBytes = 64L * 1024 * 1024;
    internal interface ITagStore
    {
        bool Exists(string file);
        string Read(string file);
        void Write(string file, string value);
    }
    sealed class NativeTagStore : ITagStore
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Exists(string file) => ES2.Exists(file + "?tag=" + Tag);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public string Read(string file) => ES2.Load<string>(file + "?tag=" + Tag);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Write(string file, string value) => ES2.Save<string>(value, file + "?tag=" + Tag);
    }
    static readonly ITagStore Native = new NativeTagStore();
    public static bool Valid(string value)
    {
        if (value == null || value.Length != 64) return false;
        bool nonzero = false;
        foreach (char c in value)
        {
            if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
            if (c != '0') nonzero = true;
        }
        return nonzero;
    }
    static string SavePath(string saveRoot)
    {
        if (string.IsNullOrEmpty(saveRoot) || !Path.IsPathRooted(saveRoot) || saveRoot.IndexOf('?') >= 0 || saveRoot.IndexOf('#') >= 0)
            throw new IOException("Некорректная папка сохранения для идентификатора мира.");
        var root = Path.GetFullPath(saveRoot);
        var file = Path.Combine(root, FileName);
        if (!File.Exists(file)) throw new IOException("Не найдено штатное сохранение мира.");
        var bytes = new FileInfo(file).Length;
        if (bytes == 0 || bytes > MaxSaveBytes) throw new IOException("Недопустимый размер штатного сохранения мира.");
        return file;
    }
    public static string ReadExisting(string saveRoot) => ReadExisting(saveRoot, Native);
    internal static string ReadExisting(string saveRoot, ITagStore store)
    {
        if (store == null) throw new ArgumentNullException("store");
        var file = SavePath(saveRoot);
        try
        {
            if (!store.Exists(file)) return null;
            var value = store.Read(file);
            if (!Valid(value)) throw new IOException("Повреждён идентификатор мира. Восстановите точную резервную копию сохранения.");
            return value;
        }
        catch (IOException) { throw; }
        catch (Exception e) { throw new IOException("Не удалось прочитать идентификатор мира из штатного сохранения.", e); }
    }
    public static string EnsureHost(string saveRoot, Action backupBeforeSeed) => EnsureHost(saveRoot, backupBeforeSeed, Native, Create);
    internal static string EnsureHost(string saveRoot, Action backupBeforeSeed, ITagStore store, Func<string> generate)
    {
        var existing = ReadExisting(saveRoot, store);
        if (existing != null) return existing; // Re-reading an existing world never rewrites its native save.
        if (backupBeforeSeed == null) throw new ArgumentNullException("backupBeforeSeed");
        if (generate == null) throw new ArgumentNullException("generate");
        backupBeforeSeed(); // The caller must throw if its backup did not complete successfully.
        existing = ReadExisting(saveRoot, store); // A concurrent valid seed wins; malformed data is never overwritten.
        if (existing != null) return existing;
        var token = generate();
        if (!Valid(token)) throw new IOException("Генератор вернул недопустимый идентификатор мира.");
        var file = SavePath(saveRoot);
        try { store.Write(file, token); }
        catch (Exception e) { throw new IOException("Не удалось записать идентификатор мира; используйте созданную резервную копию.", e); }
        var committed = ReadExisting(saveRoot, store);
        if (committed != token) throw new IOException("Запись идентификатора мира не подтверждена; используйте резервную копию.");
        return committed;
    }
    internal static string Create()
    {
        var bytes = new byte[32];
        var random = RandomNumberGenerator.Create();
        try { random.GetBytes(bytes); }
        finally { var disposable = random as IDisposable; if (disposable != null) disposable.Dispose(); }
        var value = new StringBuilder(64);
        foreach (byte b in bytes) value.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        return value.ToString();
    }
}
