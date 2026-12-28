"""Bake room-scale visibility and broad window/fixture illumination in metres."""
from pathlib import Path
import xml.etree.ElementTree as ET
import cv2
import numpy as np

assets = Path(__file__).resolve().parents[2] / "studio/Assets/Laboratory"
room = ET.parse(Path(__file__).resolve().parents[2] / "worlds/laboratory.xml")
def band(distance, width):
    return np.exp(-np.maximum(distance, 0) / width)

def save(name, occ, light):
    # Straight alpha mixture of cool indirect shade and neutral window light.
    a = np.clip(occ + light, 0, .66)
    image = np.empty((*a.shape, 4), dtype=np.uint8)
    for channel, (shadow, daylight) in enumerate(((30, 232), (23, 222), (19, 212))):
        image[:,:,channel] = (occ*shadow + daylight*light)/np.maximum(.00001,occ+light)
    image[:,:,3] = np.round(a*255)
    assert cv2.imwrite(str(assets / ("bake-"+name+".png")),image)

q=(np.arange(1024)+.5)/1024
x,y=np.meshgrid(q*16-8,8-q*16)
dx,dy=8-abs(x),8-abs(y)
occ=.31*(band(dx,.24)+band(dy,.24))+.09*(band(dx,1.3)+band(dy,1.3))
light=.15*np.exp(-((dy-1.6)/1.3)**2)*(.72+.28*np.cos(np.pi*x)**2)
save("floor",occ,light)
occ=.24*(band(dx,.3)+band(dy,.3))
light=np.zeros_like(x)
for g in room.findall(".//body[@name='lab_roof']/geom"):
    p=np.fromstring(g.get("pos"),sep=" ")
    if g.get("name").startswith("beam"): occ+=.30*band(abs(x-p[0])-.066,.16)
    if g.get("name").startswith("led"): light+=.18*band(abs(x-p[0])-.038,.14)
save("roof",occ,light)
x,z=np.meshgrid(q*16-8,5.4*(1-(np.arange(384)+.5)/384))
occ=.32*band(8-abs(x),.40)+.26*band(z,.19)+.22*band(5.4-z,.15)
for seam in (.62,2.528,4.45,5.29): occ+=.14*band(abs(z-seam),.039)
occ+=.20*band(abs((x+1)%2-1),.037)*(z>4.45)
light=.13*np.exp(-((z-4.1)/.92)**2)*(.8+.2*np.cos(np.pi*x)**2)
save("wall",occ,light)

