"""Inventory explicit Source project edges. MSBuild checks evaluated references separately."""

import os
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
ENTRIES = {
    "PuddingAgent", "PuddingDesktop", "PuddingDesktop.Guardian",
    "Pudding.ToolPlugins.Worker", "PuddingComputer.Worker", "PuddingNode.Agent",
}


def source_graph():
    graph = {}
    for directory, folders, files in os.walk(ROOT / "Source"):
        folders[:] = [d for d in folders if d not in {"bin", "obj", "node_modules", "dist", "temp", ".work"}]
        for file in files:
            if not file.endswith(".csproj"):
                continue
            path = Path(directory) / file
            if path.stem in graph:
                raise ValueError(f"Duplicate project name: {path}")
            graph[path.stem] = {
                Path(item.attrib["Include"].replace("\\", "/")).stem
                for item in ET.parse(path).iter("ProjectReference")
                if "Include" in item.attrib
            }
    return graph


def closure(graph, roots):
    pending = list(roots)
    seen = set()
    while pending:
        name = pending.pop()
        if name not in seen:
            seen.add(name)
            pending.extend(graph[name] & graph.keys())
    return seen


def main():
    graph = source_graph()
    active = closure(graph, ENTRIES)
    outside = graph.keys() - active
    print(f"Source={len(graph)} edges={sum(map(len, graph.values()))} "
          f"reachable={len(active)} outside={len(outside)}")
    for name in sorted(outside):
        print(f"  {name}")

    missing = set()
    for component, required in (
        ("PuddingGoalPolicy", {"PuddingPlatform"}),
        ("PuddingGrep", {"PuddingRuntime", "PuddingNode.Agent"}),
    ):
        consumers = {name for name in active if component in graph[name]}
        print(f"{component} <- {', '.join(sorted(consumers))}")
        if component not in active or not required <= consumers:
            missing.add(component)
    if missing:
        raise SystemExit(f"Missing production references: {', '.join(sorted(missing))}")


if __name__ == "__main__":
    main()
