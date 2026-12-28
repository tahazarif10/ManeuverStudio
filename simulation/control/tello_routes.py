"""Geometry for position commands in the loopback Tello SDK."""

import math

import numpy as np


class Line:
    def __init__(self, start, end):
        self.start = start
        self.length = float(np.linalg.norm(end - start))
        self.direction = (end - start) / self.length
        self.altitudes = (start[2], end[2])

    def sample(self, distance):
        return self.start + self.direction * distance, self.direction


class Arc:
    def __init__(self, start, via, end):
        first, last = via - start, end - start
        normal = np.cross(first, last)
        normal_sq = normal @ normal
        if normal_sq < 1e-12:
            raise ValueError("curve points must define a circle")
        self.center = start + (
            (first @ first) * np.cross(last, normal) + (last @ last) * np.cross(normal, first)
        ) / (2 * normal_sq)
        self.radius = float(np.linalg.norm(start - self.center))
        if not 0.5 - 1e-9 <= self.radius <= 10.0 + 1e-9:
            raise ValueError("curve radius outside 0.5-10 m")
        self.u = (start - self.center) / self.radius
        self.v = np.cross(normal / math.sqrt(normal_sq), self.u)
        last_radius = end - self.center
        sweep = math.atan2(last_radius @ self.v, last_radius @ self.u) % math.tau
        self.length = self.radius * sweep
        # The arcing path can pass above or below every commanded waypoint.
        peak = math.atan2(self.v[2], self.u[2]) % math.tau
        extrema = [start[2], end[2]]
        for angle in (peak, (peak + math.pi) % math.tau):
            if 0 < angle < sweep:
                extrema.append(self.sample(angle * self.radius)[0][2])
        self.altitudes = extrema

    def sample(self, distance):
        angle = distance / self.radius
        cosine, sine = math.cos(angle), math.sin(angle)
        point = self.center + self.radius * (self.u * cosine + self.v * sine)
        direction = self.v * cosine - self.u * sine
        return point, direction
