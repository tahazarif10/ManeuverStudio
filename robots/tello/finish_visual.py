"""Finish the current Tello visual export in body-local metres (offline authoring)."""
from pathlib import Path
import math
import xml.etree.ElementTree as ET
import numpy as np
import cv2


def unit(v):
    return v / np.maximum(np.linalg.norm(v, axis=-1, keepdims=True), 1e-18)


def smooth_groups(points, faces):
    corners = points[faces]
    normals = unit(np.cross(corners[:, 1]-corners[:, 0], corners[:, 2]-corners[:, 0]))
    adjacency = [[] for _ in points]
    for tri, face in enumerate(faces):
        for slot, i in enumerate(face):
            u,v = unit(corners[tri, (slot+1)%3]-points[i]), unit(corners[tri, (slot+2)%3]-points[i])
            angle = math.atan2(np.linalg.norm(np.cross(u,v)), np.dot(u,v))
            adjacency[i].append((tri,slot,angle))
    indices = np.empty_like(faces)
    pos, norm = [], []
    for i, incident in enumerate(adjacency):
        pending = set(range(len(incident)))
        while pending:
            cluster = [pending.pop()]
            for a in cluster:
                t = incident[a][0]
                adjacent = [b for b in pending if normals[t] @ normals[incident[b][0]] > .64
                            and len(set(faces[t]) & set(faces[incident[b][0]])) >= 2]
                pending.difference_update(adjacent)
                cluster.extend(adjacent)
            total = np.zeros(3)
            for a in cluster:
                t, slot, weight = incident[a]
                total += weight*normals[t]
                indices[t,slot] = len(pos)
            pos.append(points[i]); norm.append(unit(total))
    return np.array(pos), np.array(norm), indices


def crown(points, normals, faces):
    # Split the molded cover only. Tangent-plane interpolation rounds short
    # spans. Long planar cap diagonals and open/hard edges remain straight.
    pts = list(points)
    edges = {}
    counts = {}
    for a,b,c in faces:
        for i,j in ((a,b),(b,c),(c,a)):
            key = tuple(sorted((i,j))); counts[key]=counts.get(key,0)+1
    low, high = points.min(0), points.max(0)
    def mid(i,j):
        key=tuple(sorted((i,j)))
        if key not in edges:
            d=points[j]-points[i]; m=(points[i]+points[j])/2
            if counts[key]==2 and np.linalg.norm(d)<.005:
                delta=((d@normals[j])*normals[j]-(d@normals[i])*normals[i])/8
                m+=delta*min(1,.00010/max(np.linalg.norm(delta),1e-18))
            edges[key]=len(pts); pts.append(np.clip(m,low,high))
        return edges[key]
    result=[]
    for a,b,c in faces:
        x,y,z=mid(a,b),mid(b,c),mid(c,a)
        result.extend(((a,x,z),(x,b,y),(z,y,c),(x,y,z)))
    return smooth_groups(np.array(pts),np.array(result))


def finish(folder):
    path=folder/'visual_meshes.xml'
    tree=ET.parse(path); parts=[]
    for mesh in tree.getroot().findall('mesh'):
        if mesh.get('normal'): raise ValueError('Run on a fresh author_visual export')
        p=np.fromstring(mesh.get('vertex'),sep=' ').reshape(-1,3)
        f=np.fromstring(mesh.get('face'),dtype=int,sep=' ').reshape(-1,3)
        p,n,f=smooth_groups(p,f)
        if mesh.get('name')=='tello_mesh_cap': p,n,f=crown(p,n,f)
        parts.append((mesh,p,n,f))
    # Sample nearby occluders from 32 evenly distributed directions. Sparse
    # surface probes use vertices, edge midpoints and triangle centroids.
    p=np.vstack([q for _,q,_,_ in parts]); n=np.vstack([q for _,_,q,_ in parts])
    probes=[p]
    for _,q,_,f in parts:
        a,b,c=q[f].transpose(1,0,2);probes.extend(((a+b)/2,(b+c)/2,(c+a)/2,(a+b+c)/3))
    cloud=np.vstack(probes); blocked=np.zeros(len(p)); weights=np.zeros(len(p))
    for k in range(32):
        z=1-(2*k+1)/32; a=k*2.39996323
        look=np.array([math.sqrt(1-z*z)*math.cos(a),math.sqrt(1-z*z)*math.sin(a),z])
        side=unit(np.cross(look,[0,0,1])); up=np.cross(look,side)
        coords=np.rint(cloud@np.stack([side,up]).T/.00070).astype(int); coords-=coords.min(0)
        x,y=coords.T; depths=cloud@look
        buf=np.full((y.max()+1,x.max()+1),-1,dtype=np.float32)
        np.maximum.at(buf,(y,x),depths)
        dz=cv2.dilate(buf,np.ones((3,3),np.uint8))[y[:len(p)],x[:len(p)]]-depths[:len(p)]
        w=np.maximum(0,n@look);weights+=w
        blocked+=w*(dz>.0014)*np.exp(-np.maximum(dz,0)/.011)
    visibility=1-.39*blocked/np.maximum(weights,1e-6)
    offset=0
    for mesh,q,n,f in parts:
        # Keep AO away from propellers: their runtime angle is dynamic.
        prop='prop_' in mesh.get('name')
        u=np.ones(len(q)) if prop else visibility[offset:offset+len(q)]
        uv=np.column_stack((u,np.clip((q[:,2]+.025)/.05,0,1)))
        for key,data,fmt in [('vertex',q,'%.8f'),('normal',n,'%.6f'),('face',f,'%d'),('texcoord',uv,'%.5f')]:
            mesh.set(key,' '.join(fmt%v for v in data.ravel()))
        offset+=len(q)
    tree.write(path,encoding='unicode')
    print(sum(len(f) for _,_,_,f in parts),'triangles',len(p),'vertices')


if __name__=='__main__': finish(Path(__file__).parent)

