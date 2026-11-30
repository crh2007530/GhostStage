"""Pack ASCII schematic XML in Multisim's block-based PKWARE container."""
from pathlib import Path
import struct
import sys

library, source, output = sys.argv[1:]
sys.path.insert(0, library)
import dclimplode as dcl

data = Path(source).read_bytes()
with Path(output).open("xb") as stream:
    stream.write(b"MSMCompressedElectronicsWorkbenchXML")
    stream.write(struct.pack("<Q", len(data)))
    for start in range(0, len(data), 900000):
        block = data[start:start + 900000]
        compressor = dcl.compressobj(dcl.CMP_ASCII, 4096)
        packed = compressor.compress(block) + compressor.flush()
        stream.write(struct.pack("<II", len(block), len(packed)))
        stream.write(packed)
