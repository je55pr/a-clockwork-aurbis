using System;
using System.Linq;
using Godot;

namespace EsoTest;

internal sealed class EsoFirstPersonMotion
{
    internal const int SampleRate = 30;
    internal sealed record Phase(string Id, string Name, float PlaybackSeconds);
    internal readonly record struct Pose(EsoHumanoidWalkRetarget.Frame First, EsoHumanoidWalkRetarget.Frame Second,
        float Weight, float Blend)
    {
        internal Transform3D Delta(int driver) => First.Deltas[driver].InterpolateWith(Second.Deltas[driver], Weight);
    }

    private readonly Phase[] _phases;
    private readonly EsoHumanoidWalkRetarget.Clip[] _clips;
    internal float Duration { get; }

    internal EsoFirstPersonMotion(Phase[] phases, EsoHumanoidWalkRetarget.Clip[] clips)
    {
        _phases = phases;
        _clips = clips;
        Duration = phases.Sum(phase => phase.PlaybackSeconds);
    }

    internal Pose Sample(float time)
    {
        int index = 0;
        float withinPhase = time;
        while (index < _phases.Length - 1 && withinPhase >= _phases[index].PlaybackSeconds)
        {
            withinPhase -= _phases[index].PlaybackSeconds;
            index++;
        }
        var clip = _clips[index];
        float sourceTime = Mathf.Clamp(withinPhase / _phases[index].PlaybackSeconds, 0f, 1f) * clip.Duration;
        var (first, second, weight) = clip.Sample(sourceTime, loop: false);
        float blend = Mathf.SmoothStep(0f, 0.13f, time) * (1f - Mathf.SmoothStep(Duration - 0.22f, Duration, time));
        return new Pose(first, second, weight, blend);
    }

    internal static int FindArmDriver(EsoHumanoidWalkRetarget.Clip reference, string binding)
    {
        string native = binding[..^2] switch
        {
            "arm_0" => "clavicle",
            "arm_1" => "upperArm",
            "arm_2" => "upperArmTwst",
            "arm_3" => "forearm",
            "arm_4" => "forearmTwst",
            "arm_5" or "arm_6" => "hand",
            "fng_1" => "index01",
            "fng_2" => "middle02",
            "fng_3" => "ring02",
            "fng_4" => "pinkey02",
            "fng_5" => "thumb01",
            _ => throw new ArgumentException($"Unmapped first-person binding {binding}", nameof(binding))
        };
        return reference.FindDriver("mshBn_" + native + binding[^2..]);
    }
}
