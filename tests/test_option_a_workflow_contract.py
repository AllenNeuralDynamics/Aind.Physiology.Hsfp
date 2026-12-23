"""Check wiring specific to the isolated Option A workflow without opening hardware."""
import xml.etree.ElementTree as ET
from pathlib import Path

from test_workflow_contract import NS, XSI, named_group, resolve_property


SRC = Path(__file__).parents[1] / "src"


def _workflow(path):
    return ET.parse(SRC / path).find("b:Workflow", NS)


def _nodes(graph):
    return list(graph.find("b:Nodes", NS))


def _links(graph, first, second):
    return any(int(edge.get("From")) == first and int(edge.get("To")) == second
               for edge in graph.find("b:Edges", NS))


def _kind(node):
    target = node.find("b:Combinator", NS)
    return (node if target is None else target).get(XSI, "").split(":")[-1]


def _index(graph, kind):
    return next(index for index, node in enumerate(_nodes(graph)) if _kind(node) == kind)


def _connected(graph, first, second):
    assert _links(graph, _index(graph, first), _index(graph, second))


def test_option_a_routes_from_raw_camera_into_bundles_without_camera_bundling():
    outer = _workflow("option-a.bonsai")
    graph = named_group(_nodes(outer), "Option A acquisition").find("b:Workflow", NS)
    camera = named_group(_nodes(graph), "Camera").find("b:Workflow", NS)
    assert resolve_property(outer, "FramesPerLightSource") == [
        ("p1:HsfpOptionASettings", "FramesPerLightSource", None)
    ]
    assert resolve_property(outer, "SettingsPath") == [
        ("p1:HsfpOptionASettings", "SettingsPath", None)
    ]
    assert not any(_kind(node) in {"Mod", "Processing"} for node in _nodes(camera))
    _connected(camera, "Frames", "HsfpOptionARoute")
    _connected(camera, "HsfpOptionARoute", "GroupBy")
    camera_element = _nodes(camera)[_index(camera, "HsfpCamera")].find("b:Combinator", NS)
    assert [element.text for element in camera_element.findall("{*}EnableBundling")] == ["false"]
    camera_group = _nodes(graph).index(named_group(_nodes(graph), "Camera"))
    assert not any(int(edge.get("From")) == camera_group for edge in graph.find("b:Edges", NS))


def test_verified_drain_and_abort_share_same_close_path():
    outer = _workflow("option-a.bonsai")
    graph = named_group(_nodes(outer), "Option A acquisition").find("b:Workflow", NS)
    _connected(graph, "HsfpOptionAProgress", "PublishSubject")
    complete = _index(graph, "HsfpOptionAComplete")
    assert any(_links(graph, complete, i) and node.findtext("b:Name", namespaces=NS) == "EndExperiment"
               for i, node in enumerate(_nodes(graph)))
    _connected(outer, "GroupWorkflow", "HsfpOptionASaveStatus")
    _connected(outer, "HsfpOptionASaveStatus", "WorkflowOutput")
    teensy = named_group(_nodes(graph), "Teensy").find("b:Workflow", NS)
    _connected(teensy, "SerialReadLine", "HsfpOptionASerial")
    _connected(teensy, "HsfpOptionASerial", "PublishSubject")
    writer = _index(teensy, "SerialWriteLine")
    serializer = _index(teensy, "HsfpOptionASerialWrites")
    incoming = [int(edge.get("From")) for edge in teensy.find("b:Edges", NS)
                if int(edge.get("To")) == writer]
    assert incoming == [serializer]
    send = next(i for i, node in enumerate(_nodes(teensy))
                if any(child.text == "SendToTeensy" for child in node
                       if child.tag.endswith("}Name")) and _kind(node) == "BehaviorSubject")
    assert _links(teensy, send, serializer)
    _connected(teensy, "HsfpOptionAStart", "TakeUntil")
    stop_gate = _index(teensy, "TakeUntil")
    assert any(_links(teensy, i, stop_gate) and node.findtext("b:Name", namespaces=NS) == "EndExperiment"
               for i, node in enumerate(_nodes(teensy)))


def test_option_a_acquisition_and_counter_test_request_the_same_dcam_buffer():
    for file, kind in (("option-a.bonsai", "HsfpCamera"), ("option-a-camera-counter-test.bonsai", "C13440")):
        graph = _workflow(file)
        cameras = [node for node in graph.findall(".//b:Combinator", NS)
                   if node.get(XSI, "").split(":")[-1] == kind]
        assert len(cameras) == 1, file
        assert cameras[0].findtext("{*}BufferFrameCount") == "200", file


def test_standalone_logging_writes_once_and_preview_is_throttled():
    logging = _workflow("Extensions/OptionALogging.bonsai").find("b:Nodes/b:Expression/b:Workflow", NS)
    writer = _index(logging, "HsfpOptionAWriteChannel")
    assert any(_links(logging, i, writer) and node.findtext("b:Name", namespaces=NS) == "FrameStreams"
               for i, node in enumerate(_nodes(logging)))
    assert all(_kind(node) != "FileCopy" for node in _nodes(logging))
    controls = _workflow("Extensions/OptionAControls.bonsai")
    assert len(controls.findall(f".//b:Combinator[@{XSI}='option:HsfpOptionAPreview']", NS)) == 1
    gui = "{clr-namespace:Bonsai.Gui;assembly=Bonsai.Gui}"
    abort = controls.find(f".//{gui}Text[.='Abort']/..")
    assert abort.findtext(f"{gui}Name") == "Abort"


def test_control_panels_use_default_layout_styles_and_start_disabled():
    controls = _workflow("Extensions/OptionAControls.bonsai")
    gui = "{clr-namespace:Bonsai.Gui;assembly=Bonsai.Gui}"
    # WinForms layout styles can only belong to one visualizer window at a time.
    assert not controls.findall(f".//{gui}RowStyle")
    assert not controls.findall(f".//{gui}ColumnStyle")
    start = controls.find(f".//{gui}Text[.='Start']/..")
    assert start.findtext(f"{gui}Enabled") == "false"
    graph = controls.find("b:Nodes/b:Expression/b:Workflow", NS)
    start_index = _nodes(graph).index(start)
    ready_index = _index(graph, "HsfpOptionACanStart")
    mapper_index = ready_index + 1
    assert _nodes(graph)[mapper_index].find("b:PropertyMappings/b:Property", NS).get("Name") == "Enabled"
    assert _links(graph, ready_index, mapper_index) and _links(graph, mapper_index, start_index)
