using System.Runtime.InteropServices;
using System.Text;

namespace GhostStage.Core;

internal static class PeControlResources
{
    private const int MaxControls = 1500;
    private const int MaxResources = 200;
    private const int MaxDepth = 32;

    private sealed record Item(string ResourceType, string Resource, int Id, int? Parent, uint? CommandId,
        string Label, string? ControlClass, bool? Enabled);

    public static (bool Ok, object Result) Scan(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            Path.GetExtension(path).ToLowerInvariant() is not (".exe" or ".dll" or ".mui" or ".cpl"))
            return (false, new { ok = false, reason = "absolute_existing_pe_path_required" });
        // Resource-only mappings do not run the module's entry point or resolve its imports.
        IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 0x00000002 | 0x00000020);
        if (module == IntPtr.Zero) return (false, new { ok = false, reason = "resource_mapping_failed", win32Error = Marshal.GetLastWin32Error() });
        var items = new List<Item>();
        var errors = new List<object>();
        int resources = 0;
        bool truncated = false;
        try
        {
            ScanType(4, "Menu");
            ScanType(5, "Dialog");
        }
        finally { FreeLibrary(module); }
        return (true, new { ok = true, path = Path.GetFullPath(path), resourceCount = resources, items, errors, truncated,
            scope = "Compiled Win32 menu and dialog templates. Dynamic and custom controls are outside the file resource tree." });

        void ScanType(int type, string kind)
        {
            EnumResourceNames(module, new IntPtr(type), (_, kindRef, nameRef, _) =>
            {
                if (resources >= MaxResources || items.Count >= MaxControls) { truncated = true; return false; }
                resources++;
                string name = ((ulong)nameRef.ToInt64() <= ushort.MaxValue) ? $"#{nameRef.ToInt64()}" : Marshal.PtrToStringUni(nameRef) ?? "";
                int checkpoint = items.Count;
                try
                {
                    IntPtr resource = FindResource(module, nameRef, kindRef);
                    if (resource == IntPtr.Zero) throw new InvalidDataException("Resource could not be located.");
                    uint size = SizeofResource(module, resource);
                    IntPtr data = LockResource(LoadResource(module, resource));
                    if (data == IntPtr.Zero || size is 0 or > 1_048_576) throw new InvalidDataException("Invalid or oversized resource.");
                    var bytes = new byte[size];
                    Marshal.Copy(data, bytes, 0, bytes.Length);
                    using var reader = new BinaryReader(new MemoryStream(bytes));
                    if (type == 4)
                    {
                        ushort version = reader.ReadUInt16();
                        ushort offset = reader.ReadUInt16();
                        if (version > 1) throw new InvalidDataException("Unknown menu format.");
                        Seek(reader, 4 + offset);
                        ReadMenu(reader, version == 1, null, 0, name);
                    }
                    else ReadDialog(reader, name);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                {
                    items.RemoveRange(checkpoint, items.Count - checkpoint);
                    errors.Add(new { kind, resource = name, message = ex.Message });
                }
                return true;
            }, IntPtr.Zero);
        }

        void ReadMenu(BinaryReader reader, bool extended, int? parent, int depth, string resource)
        {
            if (depth >= MaxDepth) { truncated = true; throw new InvalidDataException("Menu template nesting limit."); }
            bool end;
            do
            {
                if (items.Count >= MaxControls) { truncated = true; return; }
                uint id;
                uint flags;
                bool popup;
                bool enabled;
                bool separator;
                if (extended)
                {
                    Align(reader);
                    uint itemType = reader.ReadUInt32();
                    uint state = reader.ReadUInt32();
                    id = reader.ReadUInt32();
                    flags = reader.ReadUInt16();
                    popup = (flags & 1) != 0;
                    enabled = (state & 3) == 0;
                    separator = (itemType & 0x800) != 0;
                }
                else
                {
                    flags = reader.ReadUInt16();
                    popup = (flags & 0x10) != 0;
                    id = popup ? 0u : reader.ReadUInt16();
                    enabled = (flags & 3) == 0;
                    separator = (flags & 0x800) != 0;
                }
                string label = ReadString(reader);
                end = (flags & 0x80) != 0;
                int current = items.Count + 1;
                if (!separator && (popup || id != 0 || label.Length != 0))
                    items.Add(new("Menu", resource, current, parent, popup && id == 0 ? null : id, label, popup ? "Submenu" : "Command", enabled));
                if (popup)
                {
                    if (extended) { Align(reader); reader.ReadUInt32(); }
                    ReadMenu(reader, extended, separator ? parent : current, depth + 1, resource);
                }
            } while (!end);
        }

        void ReadDialog(BinaryReader reader, string resource)
        {
            bool extended = reader.ReadUInt32() == 0xFFFF0001;
            Seek(reader, extended ? 12 : 0);
            uint style = reader.ReadUInt32();
            if (!extended) reader.ReadUInt32();
            int count = reader.ReadUInt16();
            Skip(reader, 8); // Geometry
            ReadField(reader); // Menu
            ReadField(reader); // Dialog class
            string title = ReadField(reader);
            if ((style & 0x40) != 0)
            {
                Skip(reader, extended ? 6 : 2);
                ReadString(reader);
            }
            int parent = items.Count + 1;
            items.Add(new("Dialog", resource, parent, null, null, title, "Dialog", (style & 0x08000000) == 0));
            for (int i = 0; i < count; i++)
            {
                if (items.Count >= MaxControls) { truncated = true; return; }
                Align(reader);
                if (extended) Skip(reader, 8);
                uint controlStyle = reader.ReadUInt32();
                if (!extended) reader.ReadUInt32();
                Skip(reader, 8);
                uint id = extended ? reader.ReadUInt32() : reader.ReadUInt16();
                string controlClass = ReadField(reader);
                string label = ReadField(reader);
                ushort extra = reader.ReadUInt16();
                if (extra != 0) Skip(reader, extended ? extra : extra - 2);
                controlClass = controlClass switch
                {
                    "#128" => "Button", "#129" => "Edit", "#130" => "Static",
                    "#131" => "ListBox", "#132" => "ScrollBar", "#133" => "ComboBox", _ => controlClass
                };
                uint? commandId = id == uint.MaxValue || (!extended && id == ushort.MaxValue) ? null : id;
                items.Add(new("Dialog", resource, items.Count + 1, parent, commandId, label, controlClass, (controlStyle & 0x08000000) == 0));
            }
        }
    }

    private static void Seek(BinaryReader reader, long position)
    {
        if (position < 0 || position > reader.BaseStream.Length) throw new InvalidDataException("Resource offset is out of bounds.");
        reader.BaseStream.Position = position;
    }

    private static void Skip(BinaryReader reader, int length)
    {
        if (length < 0) throw new InvalidDataException("Resource field length is invalid.");
        Seek(reader, reader.BaseStream.Position + length);
    }

    private static void Align(BinaryReader reader) => Seek(reader, (reader.BaseStream.Position + 3) & ~3L);

    private static string ReadField(BinaryReader reader)
    {
        ushort marker = reader.ReadUInt16();
        if (marker == 0) return "";
        if (marker == ushort.MaxValue) return $"#{reader.ReadUInt16()}";
        reader.BaseStream.Position -= 2;
        return ReadString(reader);
    }

    private static string ReadString(BinaryReader reader)
    {
        var text = new StringBuilder();
        ushort value;
        while ((value = reader.ReadUInt16()) != 0)
        {
            if (text.Length >= 4096) throw new InvalidDataException("Resource label exceeds the length limit.");
            text.Append((char)value);
        }
        return text.ToString();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool ResourceNameCallback(IntPtr module, IntPtr type, IntPtr name, IntPtr context);
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", EntryPoint = "EnumResourceNamesW")]
    private static extern bool EnumResourceNames(IntPtr module, IntPtr type, ResourceNameCallback callback, IntPtr context);
    [DllImport("kernel32.dll", EntryPoint = "FindResourceW")]
    private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr data);
}
