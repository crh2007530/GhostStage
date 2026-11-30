using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace GhostStage.Core;

internal static class MultisimDesign
{
    private const int MaxDesignBytes = 8 * 1024 * 1024;

    internal sealed record Divider(double InputVolts, int ComponentCount, int WireCount);

    public static Divider ReadDivider(string path)
    {
        using var stream = File.OpenRead(path);
        ReadOnlySpan<byte> magic = "MSMCompressedElectronicsWorkbenchXML"u8;
        Span<byte> header = stackalloc byte[magic.Length];
        stream.ReadExactly(header);
        if (!header.SequenceEqual(magic)) throw new InvalidDataException("Not a Multisim design file.");
        Span<byte> sizes = stackalloc byte[8];
        stream.ReadExactly(sizes);
        long total = BinaryPrimitives.ReadInt64LittleEndian(sizes);
        if (total is <= 0 or > MaxDesignBytes) throw new InvalidDataException("Unsupported Multisim design size.");

        byte[] xml = new byte[(int)total];
        int written = 0;
        while (written < total)
        {
            stream.ReadExactly(sizes);
            int expanded = BinaryPrimitives.ReadInt32LittleEndian(sizes);
            int packed = BinaryPrimitives.ReadInt32LittleEndian(sizes[4..]);
            if (expanded <= 0 || expanded > total - written || packed <= 0 || packed > MaxDesignBytes ||
                packed > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid Multisim design block size.");
            byte[] compressed = new byte[packed];
            stream.ReadExactly(compressed);
            PkwareBlast.Decode(compressed, xml.AsSpan(written, expanded));
            written += expanded;
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected trailing design data.");

        using var text = new StringReader(Encoding.Latin1.GetString(xml));
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
            CheckCharacters = false, MaxCharactersInDocument = MaxDesignBytes });
        var document = XDocument.Load(reader);
        var circuit = document.Descendants("CiCircuit").Single();
        var componentList = circuit.Element("Components") ?? throw new InvalidDataException("Missing circuit component list.");
        var registered = componentList.Elements("Item")
            .Select(e => (string?)e.Attribute("CiID")).ToHashSet();
        var elements = circuit.Parent?.Parent ?? throw new InvalidDataException("Missing circuit element table.");
        var components = elements.Elements("Item")
            .Where(item => registered.Contains((string?)item.Attribute("CiID")))
            .Elements("CiComponent").ToArray();
        if (registered.Count != 4 || components.Length != 4 ||
            !components.Select(c => (string?)c.Attribute("LocalName")).ToHashSet()
                .SetEquals(["&ASC0", "&ASCR1", "&ASCR2", "&ASCVCC"]))
            throw new InvalidDataException("The divider's four electrical components are missing.");
        var supply = components.Single(c => (string?)c.Attribute("LocalName") == "&ASCVCC");
        var parameter = supply.Descendants("parameters").First().Elements("Item").First().Attribute("Value")?.Value;
        if (parameter is null || !parameter.StartsWith("&ASC", StringComparison.Ordinal) ||
            !double.TryParse(parameter[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out double volts) ||
            volts != 5.0)
            throw new InvalidDataException("The project does not contain a 5 V simulated supply.");
        int wires = document.Descendants("CIITLinkComp").Count(link => link.Attribute("Connect1") is not null
            && link.Attribute("Connect2") is not null && link.Attribute("Node") is not null);
        if (wires != 3) throw new InvalidDataException("The divider does not contain three wires.");
        return new(volts, components.Length, wires);
    }
}
