"""Camera consumers at the worker's existing telemetry boundary."""

from simulation.engine import observe


def mission_images(sim, low_level, recording, preview_mask, camera_stream):
    # Preview demand can suppress optional images, never guidance or recording.
    # SIL2's scheduled controller samples are taken independently by the controller.
    forward_guidance = not low_level and callable(sim.guide_forward)
    downward_guidance = not low_level and not forward_guidance
    onboard, center = observe(sim) if recording or downward_guidance or not preview_mask & 2 else (None, None)
    forward = None
    if sim.forward_camera_id >= 0 and (recording or forward_guidance or not preview_mask & 1):
        # Reuse a scheduled exposure without consuming the sampler's next tick.
        forward = (camera_stream.render(sim.data.time) if camera_stream is not None
                   else sim.frame(sim.forward_camera_id))
    return onboard, center, forward
