using System;
using System.Collections.Generic;
using Godot;

namespace EsoTest;

/// <summary>
/// Moves an independently skinned attachment in the same model coordinates as its
/// body. A joint's world-space motion is applied to the attachment's own authored rest.
/// </summary>
internal sealed class SkinnedAttachmentMotion
{
    private sealed record Link(int DriverBone, Transform3D DriverInverseRest, Transform3D AttachmentRest);

    private readonly Skeleton3D _driver;
    private readonly Skeleton3D _attachment;
    private readonly Link?[] _links;
    private readonly Transform3D[] _attachmentPoses;

    internal SkinnedAttachmentMotion(Skeleton3D driver, Skeleton3D attachment, IReadOnlyList<string> joints,
        (string Driver, string Attachment)? optionalJoint = null)
    {
        if (driver == attachment || joints.Count == 0)
            throw new ArgumentException("Attachment motion requires two skeletons and at least one joint");

        _driver = driver;
        _attachment = attachment;
        _links = new Link?[attachment.GetBoneCount()];
        _attachmentPoses = new Transform3D[_links.Length];
        for (int bone = 0; bone < _links.Length; bone++)
            if (attachment.GetBoneParent(bone) >= bone)
                throw new ArgumentException("Attachment bone parents must precede their children", nameof(attachment));

        void AddLink(string driverJoint, string attachmentJoint)
        {
            int source = driver.FindBone(driverJoint);
            int target = attachment.FindBone(attachmentJoint);
            if (source < 0 || target < 0 || _links[target] != null)
                throw new ArgumentException($"Invalid attachment link {driverJoint} to {attachmentJoint}", nameof(joints));

            _links[target] = new Link(source, driver.GetBoneGlobalRest(source).AffineInverse(),
                attachment.GetBoneGlobalRest(target));
        }

        foreach (string joint in joints)
            AddLink(joint, joint);
        if (optionalJoint is { } pair && attachment.FindBone(pair.Attachment) >= 0)
            AddLink(pair.Driver, pair.Attachment);
    }

    internal void Apply()
    {
        for (int bone = 0; bone < _links.Length; bone++)
        {
            int parent = _attachment.GetBoneParent(bone);
            var parentPose = parent < 0 ? Transform3D.Identity : _attachmentPoses[parent];
            var local = _attachment.GetBoneRest(bone);
            if (_links[bone] is Link link)
            {
                var motion = _driver.GetBoneGlobalPose(link.DriverBone) * link.DriverInverseRest;
                local = parentPose.AffineInverse() * motion * link.AttachmentRest;
            }
            _attachment.SetBonePose(bone, local);
            _attachmentPoses[bone] = parentPose * _attachment.GetBonePose(bone);
        }
    }
}
