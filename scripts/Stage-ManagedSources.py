"""Stage corresponding native-helper sources, preserving linked project paths."""
import shutil
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def stage(repo: Path, destination: Path) -> None:
    source = repo.resolve() / "src"
    native = source / "Starfin.Dvd.NativeHost"
    core = source / "Starfin.Dvd.Core"
    files = {
        path for path in native.rglob("*")
        if path.is_file()
        and not {"bin", "obj"}.intersection(path.relative_to(native).parts)
        and (path.suffix in {".cs", ".csproj"} or path.is_relative_to(native / "Shaders"))
    }
    project = native / "Starfin.Dvd.NativeHost.csproj"
    for item in ET.parse(project).iter("Compile"):
        path = (native / item.attrib["Include"]).resolve()
        if not path.is_relative_to(core) or not path.is_file():
            raise ValueError(f"Unexpected or missing linked helper source: {path}")
        files.add(path)
    for path in sorted(files):
        target = destination / path.relative_to(source)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, target)
    print(f"Staged {len(files)} helper source and shader files with original directory layout.")


if __name__ == "__main__":
    stage(Path(sys.argv[1]), Path(sys.argv[2]))
