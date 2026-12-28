"""Render the existing standard Tello assembly for the WPF onboarding artwork."""
from pathlib import Path
import sys
import bpy
from mathutils import Vector

output = Path(sys.argv[sys.argv.index("--") + 1])
scene = bpy.context.scene
scene.render.engine = "CYCLES"
scene.cycles.samples = 24
scene.cycles.use_denoising = True
scene.render.film_transparent = True
scene.render.resolution_x = 1440
scene.render.resolution_y = 1080
scene.render.resolution_percentage = 100
scene.render.image_settings.file_format = "PNG"
scene.render.image_settings.color_mode = "RGBA"
scene.world.use_nodes = True
background = scene.world.node_tree.nodes.get("Background")
background.inputs["Color"].default_value = (.20, .28, .40, 1)
background.inputs["Strength"].default_value = .42

def light(name, at, power, size, color):
    data = bpy.data.lights.new(name, "AREA")
    data.energy, data.shape, data.size, data.color = power, "DISK", size, color
    obj = bpy.data.objects.new(name, data)
    scene.collection.objects.link(obj)
    obj.location = at
    obj.rotation_euler = (-obj.location).to_track_quat("-Z", "Y").to_euler()

light("Key", (.14, -.18, .24), 1.7, .14, (1, .95, .90))
light("Cool fill", (.11, .13, .11), .40, .22, (.74, .83, 1))
light("Rim", (-.19, .09, .11), 1.85, .11, (.38, .69, 1))
light("Bounce", (.12, -.13, -.15), .16, .20, (.72, .87, .83))

camera = bpy.data.objects.new("Artwork", bpy.data.cameras.new("Artwork"))
scene.collection.objects.link(camera)
scene.camera = camera
camera.data.clip_start = .002
camera.data.lens = 65
camera.location = (.256, -.197, .205)
camera.rotation_euler = (Vector((.003, 0, -.007)) - camera.location).to_track_quat("-Z", "Y").to_euler()
scene.render.filepath = str(output / "tello-hero.png")
if "--family-only" not in sys.argv:
    bpy.ops.render.render(write_still=True)

# A dedicated portrait from the same geometry, lit for the family artwork.
scene.render.resolution_x = 850
scene.render.resolution_y = 1030
camera.data.lens = 55
camera.data.shift_x = .08
camera.location = (.29, -.215, .167)
camera.rotation_euler = (-camera.location).to_track_quat("-Z", "Y").to_euler()
camera.rotation_euler.rotate_axis("Z", -.16)
# Blue studio floor and real contact lighting are promotional only.
bpy.ops.mesh.primitive_plane_add(size=3, location=(0, 0, -.048))
floor = bpy.context.object
mat = bpy.data.materials.new("Blue studio")
mat.use_nodes = True
surface = mat.node_tree.nodes.get("Principled BSDF")
surface.inputs["Base Color"].default_value = (.013, .085, .23, 1)
surface.inputs["Metallic"].default_value = .25
surface.inputs["Roughness"].default_value = .46
floor.data.materials.append(mat)
scene.render.film_transparent = False
scene.render.filepath = str(output / "tello-family.png")
bpy.ops.render.render(write_still=True)
bpy.data.objects.remove(floor, do_unlink=True)
if "--family-only" in sys.argv:
    sys.exit(0)
camera.data.shift_x = 0
scene.render.film_transparent = True

scene.render.resolution_x = 1440
scene.render.resolution_y = 1080
# Render a separate mint projection layer directly from the authored shell and
# arm meshes. Freestyle uses visible contours rather than drawing every triangle.
scene.render.engine = "CYCLES"
scene.cycles.samples = 8
scene.render.use_freestyle = True
scene.view_settings.view_transform = "Standard"
layer = bpy.context.view_layer
lines = layer.freestyle_settings.linesets[0]
lines.linestyle.color = (.19, .86, .65)
lines.linestyle.thickness = 2.1
lines.linestyle.alpha = 1.0
mat = bpy.data.materials.new("Projection surface")
mat.use_nodes = True
nodes = mat.node_tree.nodes
nodes.clear()
transparent = nodes.new("ShaderNodeBsdfTransparent")
surface = nodes.new("ShaderNodeOutputMaterial")
mat.node_tree.links.new(transparent.outputs[0], surface.inputs[0])
layer.material_override = mat
camera.data.type = "ORTHO"
camera.data.ortho_scale = .213
camera.location = (.24, -.25, .26)
camera.rotation_euler = (-camera.location).to_track_quat("-Z", "Y").to_euler()
scene.render.filepath = str(output / "tello-projection.png")
bpy.ops.render.render(write_still=True)
