"""Construct and inspect the editable divider design using an installed ms14py runtime."""
import json
from pathlib import Path
import re
import subprocess
import sys


def load_runtime(config):
    runtime = json.loads(config.read_text(encoding="utf-8-sig"))
    sys.path.insert(0, runtime["modelLibrary"])
    return runtime


def build(folder, runtime):
    from ms14py import Ms14File, edit, parse_xml, serialize

    blank = Ms14File.load(runtime["blankProject"])
    if blank.components or blank.wires or blank.nets:
        raise ValueError("The Multisim seed must be an empty native schematic.")
    normalized = re.sub(r"<(Objects|ReferencedComponents|Components|Nodes)\s*/>",
                        lambda match: f"<{match[1]}>\n</{match[1]}>", blank.raw_text)
    model = parse_xml(normalized)

    def insert_in_empty_circuit(original, tag):
        def insert(change, text):
            if re.search(tag, text):
                return original(change, text)
            anchor, = re.finditer(r"</CiCircuit>\s*</Item>", text)
            return anchor.end(), anchor.end(), "\n" + change.xml + "\n"
        return insert

    serialize._CiBlockInsert.apply = insert_in_empty_circuit(serialize._CiBlockInsert.apply, r"</Ci(?:Port|Component)>")
    edit._RawInsertAtCiNode.apply = insert_in_empty_circuit(edit._RawInsertAtCiNode.apply, "</CiNode>")
    model.add_vcc(5.0, pos=(282, 154))
    model.add_resistor("R1", 1000.0, pos=(400, 211))
    model.add_resistor("R2", 1000.0, pos=(552, 211))
    model.add_ground(pos=(678, 286))
    model.connect("VCC.VCC", "R1.1", net_name="VCC")
    model.connect("R1.2", "R2.1", net_name="OUT")
    model.connect("R2.2", "0.GND", net_name="0")
    text = registered_connectivity(model.raw_text)
    # The source template stores the simulated value separately from the visible label.
    def bind_supply(match):
        body, count = re.subn(r'(<parameters>\s*<Item Value="&amp;ASC)15\.0(")',
                              r'\g<1>5.0\g<2>', match[0])
        if count != 1:
            raise ValueError("The VCC template's DC parameter did not match.")
        return body

    text, count = re.subn(r'<CiComponent\b[^>]*LocalName="&amp;ASCVCC"[^>]*>.*?</CiComponent>',
                          bind_supply, text, flags=re.S)
    if count != 1:
        raise ValueError("The divider must have one VCC component.")
    raw = folder / "candidate.xml"
    raw.write_bytes(text.encode("latin1"))
    subprocess.run([runtime["packPython"], str(Path(__file__).with_name("pack.py")), runtime["compressionLibrary"],
                    str(raw), str(folder / "candidate.ms14")], check=True, stdin=subprocess.DEVNULL)


def registered_connectivity(text):
    circuit, = re.findall(r'<Item CiID="(\d+)" Class="CiCircuit">', text)
    node_ports = {}

    def register_node(match):
        node, attributes, body = match.groups()
        node_ports[node] = re.findall(r'<Item CiID="(\d+)"\s*/>', body)
        return (f'<Item CiID="{node}" Class="CiNode"><CiNode{attributes} Circuit="{circuit}">'
                f'<Attributes/>{body}</CiNode></Item>')

    text = re.sub(r'<Item CiID="(\d+)" Class="CiNode">\s*<CiNode\b([^>]*)>(.*?)</CiNode>\s*</Item>',
                  register_node, text, flags=re.S)
    port_nodes = {port: node for node, ports in node_ports.items() for port in ports}
    if len(node_ports) != 3 or len(port_nodes) != 6:
        raise ValueError("Expected three two-pin nets.")

    def register_port(match):
        port, body = match.groups()
        node = port_nodes[port]
        body, count = re.subn(r"<Nodes>\s*</Nodes>", f'<Nodes><Item CiID="{node}"/></Nodes>', body)
        if count != 1:
            raise ValueError("Unexpected port template.")
        return f'<Item CiID="{port}" Class="CiPort">{body}</CiPort></Item>'

    text = re.sub(r'<Item CiID="(\d+)" Class="CiPort">(.*?)</CiPort>\s*</Item>', register_port, text, flags=re.S)
    text = re.sub(r'(<CiComponent\b[^>]*\bCircuit=")\d+(")', rf'\g<1>{circuit}\g<2>', text)
    nodes = "\n".join(f'<Item CiID="{node}"/>' for node in node_ports)
    text, count = re.subn(r'(<CiCircuit\b[^>]*>\s*<Attributes\s*/>\s*<Models\s*/>\s*<Nodes>)\s*(</Nodes>)',
                          lambda match: match[1] + "\n" + nodes + "\n" + match[2], text)
    if count != 1:
        raise ValueError("Unexpected native circuit root.")
    return text


def inspect(folder):
    from ms14py import Ms14File

    design = Ms14File.load(folder / "divider.ms14")
    supply = design.get_component("VCC")
    if supply is None or supply.family != "VCC" or not re.fullmatch(r"[\d.]+V", supply.value):
        raise ValueError("The saved design did not contain the expected DC supply.")
    voltage = float(supply.value[:-1])
    if voltage != 5.0 or len(design.wires) != 3 or len(design.components) != 4:
        raise ValueError("The saved divider failed visual-object readback.")
    (folder / "project-objects.json").write_text(json.dumps(
        {"inputVolts": voltage, "wires": len(design.wires),
         "components": {item.refdes: {"family": item.family, "value": item.value} for item in design.components}},
        indent=2), encoding="utf-8")


if __name__ == "__main__":
    mode, config, folder = sys.argv[1:]
    directory = Path(folder)
    dependencies = load_runtime(Path(config))
    if mode == "build":
        build(directory, dependencies)
    elif mode == "inspect":
        inspect(directory)
    else:
        raise ValueError("Expected build or inspect.")
