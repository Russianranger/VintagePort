"""Smoke-test consecutive terrain passes on Linux with EGL and OpenGL 3.3.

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


# RenderOpaque draws these pools consecutively. Pass 2 is always two-sided.
PASSES = (0, 5, 2)
CULLING = {
    "original": (True, True, False),
    "opaque-only": (False, True, False),
    "corrected": (False, False, False),
}


def geometry(axis, direction, lod):
    # Turn each of the six axis directions toward the camera without mirroring.
    x, y, z = (axis + 1) % 3, (axis + 2) % 3, axis
    view = [0.0] * 16
    view[4 * x], view[4 * y + 1], view[4 * z + 2] = direction, 1, direction
    view[14], view[15] = -3, 1
    vertices, secondary = bytearray(), bytearray()
    for back in (0, 1):
        # Opposite normals packed as in vertexflagbits.ash. Use different atlas
        # halves for the + and - faces to distinguish near from far.
        flags = ((14 + back) << (13 + 4 * axis)) | (lod << 12)
        tex_u = 0.1875 + 0.5 * back
        for u, v in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
            pos = [0.0] * 3
            pos[x], pos[y], pos[z] = u * 0.75, v * 0.75, 0.5 - back
            vertices.extend(struct.pack("=9f2i", *pos, tex_u, 0.5, 0, 0, 0, 1, flags, 0))
            # Topsoil's second UV pair arrives as normalized signed shorts.
            # Emulate AddPackedUV and the vertex attribute conversion explicitly.
            secondary.extend(struct.pack("=2f", (tex_u * 16384 + (u > 0)) / 32767,
                                         (8192 + (v > 0)) / 32767))
    return view, vertices, secondary


def check(game):
    assets = game / "assets/game"
    ctx = gl.create_standalone_context(backend="egl", require=330)
    # One frame, three adjacent regions. No color or depth reset between passes.
    target = ctx.simple_framebuffer((64 * len(PASSES), 64))
    target.use()
    ctx.enable(gl.DEPTH_TEST | gl.BLEND)
    ctx.depth_func = "<"
    ctx.cull_face = "back"
    ctx.front_face = "ccw"
    vertices = ctx.buffer(reserve=8 * struct.calcsize("=9f2i"))
    secondary = ctx.buffer(reserve=8 * struct.calcsize("=2f"))
    indices = ctx.buffer(reserve=12 * 4)

    def make_pass(name):
        def source(ext):
            return shader_source(assets / f"shaders/{name}.{ext}", assets / "shaderincludes", 0)

        program = ctx.program(vertex_shader=source("vsh"), fragment_shader=source("fsh"))
        program["projectionMatrix"].value = (1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -0.1, 0, 0, 0, 0, 1)
        program["rgbaAmbientIn"].value = (1, 1, 1)
        program["lightPosition"].value = (0.57, 0.57, 0.57)
        program["viewDistance"].value = 128
        program["frameSize"].value = target.size
        program["liquidDepth"].value = 1
        inputs = [(vertices, "3f 2f 4f i i", "xyz", "uvIn", "rgbaLightIn", "renderFlagsIn", "colormapData")]
        if name == "chunktopsoil":
            inputs.append((secondary, "2f", "uv2In"))
            program["blockTextureSize"].value = (1 / 8, 1)
        else:
            program["viewDistanceLod0"].value = 64
        return program, ctx.vertex_array(program, inputs, indices)

    opaque = make_pass("chunkopaque")
    soil = make_pass("chunktopsoil")
    terrain = ctx.texture((8, 1), 4, bytes([255, 0, 0, 255] * 4 + [0, 0, 255, 255] * 4))
    terrain.filter = (gl.NEAREST, gl.NEAREST)
    terrain.use(0)
    depth = ctx.texture((1, 1), 4, bytes([255] * 4))
    depth.use(1)

    cases = 0
    for axis, direction, lod, single in product(range(3), (-1, 1), (0, 1), (False, True)):
        view, data, uv2 = geometry(axis, direction, lod)
        vertices.write(data)
        secondary.write(uv2)
        # A single exposed quad models a surface with no geometry behind it.
        first = 6 if single and direction < 0 else 0
        count = 6 if single else 12
        reference = {}
        for reverse, mode in product((False, True), CULLING):
            order = [0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6]
            if reverse:
                order[1::3], order[2::3] = order[2::3], order[1::3]
            indices.write(struct.pack("=12I", *order))
            target.clear(0, 1, 0, 1, depth=1)
            for slot, (pool, cull) in enumerate(zip(PASSES, CULLING[mode])):
                ctx.viewport = (64 * slot, 0, 64, 64)
                (ctx.enable if cull else ctx.disable)(gl.CULL_FACE)
                program, vao = soil if pool == 5 else opaque
                program["modelViewMatrix"].value = view
                program["alphaTest"].value = {0: 0.001, 5: 0.01, 2: 0.25}[pool]
                vao.render(gl.TRIANGLES, vertices=count, first=first)

            for slot, pool in enumerate(PASSES):
                pixels = target.read(viewport=(64 * slot, 0, 64, 64))
                if not reverse and mode == "original":
                    reference[pool] = pixels
                # Independent expectations catch an accidental restore before topsoil.
                missing = reverse and (mode == "original" and pool in (0, 5)
                                       or mode == "opaque-only" and pool == 5)
                expect_red = (direction > 0) != missing
                covered = 0 if single and missing else 48 * 48
                red, green, blue = pixels[0::3], pixels[1::3], pixels[2::3]
                visible = sum((r > b if expect_red else b > r) for r, b in zip(red, blue))
                if visible != covered or green.count(255) != 64 * 64 - covered:
                    raise AssertionError(f"Wrong face or coverage: {axis=} {direction=} {lod=} "
                                         f"{single=} {reverse=} {mode=} {pool=}")
                if not missing and pixels != reference[pool]:
                    raise AssertionError(f"Visible surface changed: {mode=} {pool=}")
                cases += 1
    # Overlap the rock and the ground in the same viewport. The later soil pass
    # must cover its exposed strip without painting over the nearer red rock.
    ctx.disable(gl.CULL_FACE)
    ctx.viewport = (0, 0, 64, 64)
    view, data, uv2 = geometry(2, 1, 0)
    vertices.write(data)
    secondary.write(uv2)
    indices.write(struct.pack("=12I", 0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6))
    target.clear(0, 1, 0, 1, depth=1)
    opaque[0]["modelViewMatrix"].value = view
    opaque[0]["alphaTest"].value = 0.001
    opaque[1].render(gl.TRIANGLES, vertices=6, first=0)
    view[12] = 0.25  # Shift eight pixels right relative to the rock.
    soil[0]["modelViewMatrix"].value = view
    soil[1].render(gl.TRIANGLES, vertices=6, first=6)
    pixels = target.read(viewport=ctx.viewport)
    pairs = list(zip(pixels[0::3], pixels[2::3]))
    if sum(r > b for r, b in pairs) != 48 * 48 or sum(b > r for r, b in pairs) != 8 * 48:
        raise AssertionError("Opaque and topsoil passes did not preserve shared depth")
    print(f"{ctx.info['GL_RENDERER']} passed {cases} terrain draws and the two-draw overlap test.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    check(parser.parse_args().game)
