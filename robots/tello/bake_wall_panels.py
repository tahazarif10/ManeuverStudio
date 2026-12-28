"""Bake the WPF panel finish in wall coordinates; preserve the physical boxes."""
from pathlib import Path
import cv2
import numpy as np
import xml.etree.ElementTree as ET

assets = Path(__file__).resolve().parents[2] / "studio/Assets/Laboratory"
room = ET.parse(Path(__file__).resolve().parents[2] / "worlds/laboratory.xml")
panels = room.findall(".//body[@name='lab_north']/geom[@material='lab_panel']")
centers = np.array([np.fromstring(g.get("pos"), sep=" ") for g in panels])
sizes = np.array([np.fromstring(g.get("size"), sep=" ") for g in panels])
lo, hi = (centers-sizes).min(0), (centers+sizes).max(0)
width = 4096
height = round(width*(hi[2]-lo[2])/(hi[0]-lo[0]))
u = lo[0]+(np.arange(width,dtype=np.float32)+.5)*(hi[0]-lo[0])/width
z = hi[2]-(np.arange(height,dtype=np.float32)+.5)*(hi[2]-lo[2])/height
x,y = np.meshgrid(u,z)
# Keep pores at close range. Suppress isolated high-frequency pixels and
# the embossed borders of the tile; joints are drawn once in room coordinates.
original = cv2.imread(str(assets/"concrete.jpg"))
tile = cv2.GaussianBlur(original[40:-40,40:-40],(0,0),1.25)
def sample(x,y):
    return cv2.remap(tile,(x*tile.shape[1]/2).astype('float32'),(y*tile.shape[0]/2).astype('float32'),
                     cv2.INTER_LINEAR,borderMode=cv2.BORDER_WRAP).astype(np.float32)
base = sample(x,y)*.58+sample(.57*x+.19*y,.61*y-.12*x)*.42
# A broad recessed shoulder remains visible after the narrow core is minified.
def recess(distance):
    return 17*np.exp(-.5*(distance/.010)**2)+8*np.exp(-.5*(distance/.029)**2)
def nearest(values, points):
    stations=np.unique(points)
    mid=(stations[1:]+stations[:-1])/2
    return np.minimum.reduce([abs(values-v) for v in mid])
joint=np.maximum(recess(nearest(x,centers[:,0])),recess(nearest(y,centers[:,2])))
shade=np.zeros_like(x)
for i,(c,h) in enumerate(zip(centers,sizes)):
    region=(np.abs(x-c[0])<1)&(np.abs(y-c[2])<.952)
    shade[region]=1.7*np.sin(i*2.39996)
    for sign in (-1,1):
        for end in (-1,1):
            r2=(x-c[0]-sign*(h[0]-.055))**2+(y-c[2]-end*(h[2]-.055))**2
            shade-=13*np.exp(-r2/(2*.007**2))
base+=(shade-joint)[:,:,None]
ao=cv2.imread(str(assets/"bake-wall.png"),cv2.IMREAD_UNCHANGED)
uvx=((.5+x/16)*ao.shape[1]-.5).astype('float32')
uvy=((1-y/5.4)*ao.shape[0]-.5).astype('float32')
light=cv2.remap(ao,uvx,uvy,cv2.INTER_LINEAR,borderMode=cv2.BORDER_REPLICATE)
a=light[:,:,3:4]/255.
base=base*(1-a)+light[:,:,:3]*a
assert cv2.imwrite(str(assets/"wall-panels.jpg"),np.uint8(np.clip(base,0,255)),[cv2.IMWRITE_JPEG_QUALITY,94])

