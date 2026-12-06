"""Smoke-test opaque chunk faces on a Linux host with EGL and OpenGL 3.3.

    python -m pip install moderngl
    python tools/shaders/opaque_faces.py /path/to/vintagestory

Set LIBGL_ALWAYS_SOFTWARE=1 for Mesa llvmpipe. Uses the supplied game's desktop
GLSL and synthetic geometry. This isolates the effect of culling and depth testing.
It does not launch the game, apply the managed patch or exercise the Android driver.
"""
import argparse
from itertools import product
from pathlib import Path
import struct

import moderngl as gl

from verify import shader_source


def geometry(axis, direction, lod):
    # Turn each of the six axis directions toward the camera without mirroring.
    x, y, z = (axis + 1) % 3, (axis + 2) % 3, axis
    view = [0.0] * 16
    view[4 * x], view[4 * y + 1], view[4 * z + 2] = direction, 1, direction
    view[14], view[15] = -3, 1
    vertices = bytearray()
    for back in (0, 1):
        # Opposite normals packed as in vertexflagbits.ash. Tint the + face red
        # and the - face blue so a far face is distinguishable from a near face.
        flags = ((14 + back) << (13 + 4 * axis)) | (lod << 12)
        for u, v in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
            pos = [0.0] * 3
            pos[x], pos[y], pos[z] = u * 0.75, v * 0.75, 0.5 - back
            vertices.extend(struct.pack("=9f2i", *pos, 0.25 + 0.5 * back, 0.5,
                                        0, 0, 0, 1, flags, 0))
    return view, vertices


def check(game):
    assets = game / "assets/game"
    ctx = gl.create_standalone_context(backend="egl", require=330)
    target = ctx.simple_framebuffer((64, 64))
    target.use()
    ctx.enable(gl.DEPTH_TEST)
    ctx.cull_face = "back"
    ctx.front_face = "ccw"

    def source(ext):
        return shader_source(assets / f"shaders/chunkopaque.{ext}", assets / "shaderincludes", 0)

    program = ctx.program(vertex_shader=source("vsh"), fragment_shader=source("fsh"))
    program["projectionMatrix"].value = (1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -0.1, 0, 0, 0, 0, 1)
    program["rgbaAmbientIn"].value = (1, 1, 1)
    program["lightPosition"].value = (0.57, 0.57, 0.57)
    program["viewDistance"].value = 128
    program["viewDistanceLod0"].value = 64
    program["alphaTest"].value = 0.001  # ChunkRenderer.RenderOpaque, pass 0.
    program["frameSize"].value = target.size
    program["liquidDepth"].value = 1
    terrain = ctx.texture((2, 1), 4, bytes([255, 0, 0, 255, 0, 0, 255, 255]))
    terrain.filter = (gl.NEAREST, gl.NEAREST)
    terrain.use(0)
    depth = ctx.texture((1, 1), 4, bytes([255] * 4))
    depth.use(1)

    vertices = ctx.buffer(reserve=8 * struct.calcsize("=9f2i"))
    indices = ctx.buffer(reserve=12 * 4)
    vao = ctx.vertex_array(program, [(vertices, "3f 2f 4f i i", "xyz", "uvIn", "rgbaLightIn",
                                      "renderFlagsIn", "colormapData")], indices)
    cases = 0
    for axis, direction, lod, single in product(range(3), (-1, 1), (0, 1), (False, True)):
        view, data = geometry(axis, direction, lod)
        vertices.write(data)
        program["modelViewMatrix"].value = view
        # A single exposed quad models a surface with no geometry behind it.
        first = 6 if single and direction < 0 else 0
        count = 6 if single else 12
        reference = None
        for reverse, cull in product((False, True), (True, False)):
            order = [0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6]
            if reverse:
                order[1::3], order[2::3] = order[2::3], order[1::3]
            indices.write(struct.pack("=12I", *order))
            (ctx.enable if cull else ctx.disable)(gl.CULL_FACE)
            target.clear(0, 1, 0, 1, depth=1)
            vao.render(gl.TRIANGLES, vertices=count, first=first)
            pixels = target.read()
            if reference is None:
                reference = pixels  # Normal winding with back-face culling.
            expect_missing = reverse and cull
            expect_red = (direction > 0) != expect_missing
            covered = 0 if single and expect_missing else 48 * 48
            red, green, blue = pixels[0::3], pixels[1::3], pixels[2::3]
            visible = sum((r > b if expect_red else b > r) for r, b in zip(red, blue))
            if visible != covered or green.count(255) != 64 * 64 - covered:
                raise AssertionError(f"Wrong face or coverage: {axis=} {direction=} {lod=} "
                                     f"{single=} {reverse=} {cull=}")
            if not expect_missing and pixels != reference:
                raise AssertionError("Two-sided draw changed the visible surface")
            cases += 1
    print(f"{ctx.info['GL_RENDERER']} passed {cases} opaque face draws.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    check(parser.parse_args().game)
