import cv2, numpy as np
from pathlib import Path
out = Path(__file__).resolve().parents[2] / 'studio' / 'Assets' / 'Laboratory'
rng=np.random.default_rng(311)
def field(n,k):
    coarse=rng.normal(size=(k,k)).astype('float32')
    padded=np.pad(coarse,1,mode='wrap')
    stride=n//k
    return cv2.resize(padded,((k+2)*stride,)*2,interpolation=cv2.INTER_CUBIC)[stride:-stride,stride:-stride]
def save(name,v,tint):
    pic=np.clip(v[:,:,None]+np.array(tint,dtype='float32'),0,255).astype('uint8')
    path = out / (name + '.jpg')
    if not cv2.imwrite(str(path), pic, [cv2.IMWRITE_JPEG_QUALITY, 94]):
        raise OSError(f'Could not write {path}')
n=2048
y,x=np.ogrid[:n,:n]
floor=128+3.1*field(n,4)+1.4*field(n,32)+1.5*field(n,256)+rng.normal(0,1.8,(n,n))
def joint(x,p):
    return np.minimum(x%p,(-x)%p)
j=np.minimum(joint(x,2048),joint(y,2048))
floor-=17*np.exp(-(j/1.2)**2)
save('plain-epoxy',floor,(2,1,0))
grid=np.minimum(joint(x,512),joint(y,512))
save('epoxy',floor+9*np.exp(-(grid/1.25)**2),(2,1,0))
n=1024
y,x=np.ogrid[:n,:n]
panel=153+3*field(n,4)+2*field(n,64)+rng.normal(0,2,(n,n))
edge=np.minimum(joint(x,n),joint(y,n))
panel+=4*np.exp(-((edge-4)/2)**2)-12*np.exp(-(edge/2)**2)
for u in (25,n-25):
 for v in (25,n-25):
    r=np.hypot(x-u,y-v)
    panel+=7*np.exp(-((r-3.1)/.85)**2)-19*np.exp(-(r/2.5)**2)
save('concrete',panel,(-2,0,1))
save('soffit',146+2*field(n,8)+rng.normal(0,1.6,(n,n))-8*np.exp(-(edge/1.5)**2),(2,0,-1))
save('frosted',204+5*field(n,4)+4*field(n,16)+2*field(n,128)+rng.normal(0,1.1,(n,n)),(5,2,-2))

# Apply the approved daylight gradient to the encoded frosted-glass base.
glass = out / 'frosted.jpg'
pixels = cv2.imread(str(glass)).astype(float)
height = np.arange(pixels.shape[0]) / pixels.shape[0]
pixels *= (.74 + .10 * np.sin(np.pi * height) ** 2)[:, None, None]
if not cv2.imwrite(str(glass), pixels.astype(np.uint8), [cv2.IMWRITE_JPEG_QUALITY, 94]):
    raise OSError(f'Could not write {glass}')
