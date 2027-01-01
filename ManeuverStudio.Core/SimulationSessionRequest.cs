namespace ManeuverStudio;

// An in-process description. The application supplies its typed settings and owns transport resources.
public sealed record SimulationSessionRequest<TSettings>(
    StudioRobotModel Robot, string ControllerId, string ControllerPath,
    StudioScenario Scenario, CourseObject[] Course, SessionWorld World,
    int PreviewWidth, int PreviewHeight, TSettings Settings);

public sealed record SessionWorld(string? Preset, WorldRobotPose? Pose, string? LaboratoryFile);
