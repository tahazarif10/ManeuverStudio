"""Verify the renderer reports startup failures without changing its configuration."""

import unittest
from unittest.mock import patch

from main import GraphicsInitializationError, create_renderer
import mujoco


class GraphicsCompatibilityTests(unittest.TestCase):
    def test_renderer_preserves_parameters(self):
        model = object()
        with patch.object(mujoco, "Renderer") as renderer:
            self.assertIs(create_renderer(model, width=640, height=480), renderer.return_value)
            renderer.assert_called_once_with(model, width=640, height=480)

    def test_renderer_reports_glfw_and_gl_initialization_failures(self):
        for error in (OSError("access violation"), mujoco.FatalError("gladLoadGL error")):
            with (self.subTest(error=error),
                  patch.object(mujoco, "Renderer", side_effect=error),
                  self.assertRaises(GraphicsInitializationError) as caught):
                create_renderer(object(), width=640, height=480)
            self.assertIs(caught.exception.__cause__, error)
            self.assertIn("OpenGL", str(caught.exception))
            self.assertIn("driver", str(caught.exception))
            self.assertIn(str(error), str(caught.exception))
