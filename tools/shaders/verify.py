"""Compile and link vanilla shader pairs from a user's extracted Linux game client.

python tools/shaders/verify.py /path/to/vintagestory --expected 9
Use --expected 7 for 1.23.0-pre.3. Requires a JDK and glslangValidator on PATH.
Game assets are only read from the supplied directory. This checks desktop GLSL
and cross-stage interfaces, not driver behavior or pixels on a handheld.
"""
import argparse
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory


PASSES = ("sky", "nightsky", "woittest", "blockhighlights", "cloudmap", "clouds",
          "celestialobject", "rift", "aurora", "machinegear", "chunkopaque",
          "chunktopsoil", "chunktransparent", "chunkliquid")
TOOLS = Path(__file__).resolve().parent
REPO = TOOLS.parent.parent


def expand(file, includes, seen):
    def include(match):
        name = match.group(1).strip()
        if name in seen:
            return ""
        seen.add(name)
        return expand(includes / name, includes, seen)
    return re.sub(r"(?m)^#include\s+([^\r\n]+)", include, file.read_text(encoding="utf-8-sig"))


def shader_source(file, includes, level):
    # ShaderRegistry injects distinct sets of macros into the two stages, just after #version.
    macros = dict(SSAOLEVEL=level, SHADOWQUALITY=level, DYNLIGHTS=2 * level, GODRAYS=level,
                  FOAMEFFECT=level, SHINYEFFECT=level, NORMALVIEW=0)
    if file.suffix == ".fsh":
        macros.update(FXAA=1, BLOOM=1, USEOIT=1)
    else:
        macros.update(USESSBO=0, MINBRIGHT=0.1, WAVINGSTUFF=1, MAXANIMATEDELEMENTS=46)
    definitions = "".join(f"#define {key} {value}\n" for key, value in macros.items())
    return expand(file, includes, set()).replace("\n", "\n" + definitions, 1)


def verify(game, expected, work):
    for path in ("game/shaders", "game/shaderincludes", "survival/shaders"):
        shutil.copytree(game / "assets" / path, work / "assets" / path)
    patch = REPO / "app/src/main/java/git/artdeell/dnbootstrap/assets/ShaderCompatibility.java"
    subprocess.run(["javac", "-d", work, patch, TOOLS / "CheckShaders.java"], check=True)
    subprocess.run(["java", "-cp", work, "CheckShaders", work, str(expected)], check=True)

    includes = work / "assets/game/shaderincludes"
    for name in PASSES:
        fragment = next((work / "assets").glob(f"*/shaders/{name}.fsh"))
        for level in (0, 1, 2):
            for suffix, stage in ((".vsh", "vert"), (".fsh", "frag")):
                source = shader_source(fragment.with_suffix(suffix), includes, level)
                (work / f"program.{stage}").write_text(source)
            result = subprocess.run(["glslangValidator", "-l", "program.vert", "program.frag"],
                                    cwd=work, capture_output=True, text=True)
            if result.returncode:
                raise RuntimeError(f"{name}, level {level}\n{result.stdout}\n{result.stderr}")
    print(f"{expected} recognized vanilla patches, second run idempotent, "
          f"{3 * len(PASSES)} GLSL programs linked.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("--expected", required=True, type=int)
    args = parser.parse_args()
    with TemporaryDirectory() as temp:
        verify(args.game, args.expected, Path(temp))
