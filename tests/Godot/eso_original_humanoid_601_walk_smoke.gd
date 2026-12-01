extends SceneTree

# Run with --fixed-fps 60 and the same local asset setup as the 601 assembly smoke.
func _initialize() -> void:
    call_deferred("_check")

func _key(scene: Node, keycode: Key) -> void:
    var event := InputEventKey.new()
    event.keycode = keycode
    event.pressed = true
    scene._Input(event)

func _fail(message: String) -> void:
    push_error(message)
    quit(1)

func _has_authored_binds(mesh: MeshInstance3D) -> bool:
    var skeleton := mesh.get_node_or_null(mesh.skeleton) as Skeleton3D
    if skeleton == null or mesh.skin == null:
        return false
    for bind in mesh.skin.get_bind_count():
        var bone := mesh.skin.get_bind_bone(bind)
        var skin_delta := skeleton.get_bone_global_pose(bone) * mesh.skin.get_bind_pose(bind)
        if skin_delta.origin.length() > 0.0002 or not skin_delta.basis.is_equal_approx(Basis.IDENTITY):
            return false
    return true

func _check() -> void:
    var scene := (load("res://scenes/eso_original_humanoid_601_assembly.tscn") as PackedScene).instantiate()
    root.add_child(scene)
    var rig := scene.get_node_or_null("OriginalMergedCustomizationSkeleton") as Skeleton3D
    if rig == null or not scene.IsOriginalCustomizationRest:
        _fail("601 assembly did not start at its authored rest")
        return

    var left_ankle := rig.find_bone("leg_4_L")
    var right_ankle := rig.find_bone("leg_4_R")
    var wrist := rig.find_bone("arm_5_L")
    var head := rig.find_bone("H")
    var scalp := rig.find_bone("H_skull")
    var parts: Array[MeshInstance3D] = []
    for node in rig.get_children():
        if node is MeshInstance3D:
            parts.append(node)
    if parts.size() != 9 or [left_ankle, right_ankle, wrist, head, scalp].has(-1):
        _fail("The walking preview requires all eight body parts and its bound hair")
        return

    var robe := rig.get_node_or_null("Original601_LegsUpper_601") as MeshInstance3D
    if robe == null or robe.get_node_or_null(robe.skeleton) != rig:
        _fail("The robe did not start on its original body rig")
        return
    var shin := rig.get_node_or_null("Original601_LegsLower_601") as MeshInstance3D
    var hair := rig.get_node_or_null("OriginalHair_0029A87F") as MeshInstance3D
    var belt := scene.get_node_or_null("OriginalMephalaAccessories/Original8343Belt") as MeshInstance3D
    var helmet_rig := rig.get_node_or_null("Original601HelmetSkeleton") as Skeleton3D
    var helmet := rig.get_node_or_null("Original601HelmetSkeleton/Original601_Mephala_Helmet_A") as MeshInstance3D
    if shin == null or hair == null or belt == null or helmet_rig == null or helmet == null:
        _fail("The original 8343 appearance is missing a body, hair, or accessory instance")
        return
    if not scene.SourceAppearanceActive or not scene.HasSourceBodyMaterial or \
            shin.is_visible_in_tree() or hair.is_visible_in_tree() or \
            not belt.is_visible_in_tree() or not helmet.is_visible_in_tree():
        _fail("Appearance 8343 did not use its source material and exact visible slot selection")
        return
    if belt.skin.get_bind_count() != 3 or helmet.skin.get_bind_count() != 18 or \
            not _has_authored_binds(belt) or not _has_authored_binds(helmet):
        _fail("An appearance 8343 accessory lost its original skin bindings")
        return

    _key(scene, KEY_B)
    if scene.SourceAppearanceActive or not shin.is_visible_in_tree() or not hair.is_visible_in_tree() or \
            belt.is_visible_in_tree() or helmet.is_visible_in_tree():
        _fail("Raw body mode did not restore the excluded lower legs and separate hairstyle")
        return
    _key(scene, KEY_B)
    var helmet_head := helmet_rig.find_bone("H")
    if helmet_head < 0 or helmet_rig.get_bone_global_rest(helmet_head).is_equal_approx(rig.get_bone_global_rest(head)):
        _fail("The helmet must keep its distinct authored head rest")
        return
    var body_head_inverse_rest := rig.get_bone_global_rest(head).affine_inverse()
    var helmet_head_inverse_rest := helmet_rig.get_bone_global_rest(helmet_head).affine_inverse()
    var original_robe_mesh := robe.mesh
    var original_robe_skin := robe.skin
    var wrist_rest := rig.get_bone_global_rest(wrist).origin
    var scalp_from_head := rig.get_bone_global_rest(head).affine_inverse() * rig.get_bone_global_rest(scalp)
    _key(scene, KEY_W)
    if not scene.WalkActive or scene.IsOriginalCustomizationRest:
        _fail("601 GEN_Walk preview did not start")
        return

    var robe_rig := rig.get_node_or_null("Original601RobeSkeleton") as Skeleton3D
    if robe_rig == null or robe.get_node_or_null(robe.skeleton) != robe_rig or \
            robe.mesh != original_robe_mesh or robe.skin != original_robe_skin:
        _fail("The walking robe did not preserve its source mesh and skin on its own rig")
        return
    if robe_rig.get_bone_count() != rig.get_bone_count():
        _fail("Moving the robe changed its numeric bind indices")
        return
    for bone in rig.get_bone_count():
        if robe_rig.get_bone_name(bone) != rig.get_bone_name(bone) or \
                not robe_rig.get_bone_global_rest(bone).is_equal_approx(rig.get_bone_global_rest(bone)):
            _fail("The robe rig changed a source bind rest")
            return
    var robe_hip := rig.find_bone("leg_1_L")
    var robe_drape := rig.find_bone("leg_2_L")
    if [robe_hip, robe_drape].has(-1):
        _fail("The robe rig is missing its hip or drape control")
        return

    var left_leads := false
    var right_leads := false
    var hand_moves := false
    var robe_moves := false
    for frame in 72:
        await process_frame
        var left := rig.get_bone_global_pose(left_ankle).origin
        var right := rig.get_bone_global_pose(right_ankle).origin
        left_leads = left_leads or left.z - right.z > 0.15
        right_leads = right_leads or right.z - left.z > 0.15
        hand_moves = hand_moves or rig.get_bone_global_pose(wrist).origin.distance_to(wrist_rest) > 0.1
        var head_pose := rig.get_bone_global_pose(head)
        if not left.is_finite() or not right.is_finite() or not head_pose.is_finite():
            _fail("601 walk contained a non-finite body pose")
            return
        var posed_scalp := head_pose.affine_inverse() * rig.get_bone_global_pose(scalp)
        if not posed_scalp.is_equal_approx(scalp_from_head):
            _fail("Scalp stopped following the head during GEN_Walk")
            return
        var head_motion := head_pose * body_head_inverse_rest
        var helmet_motion := helmet_rig.get_bone_global_pose(helmet_head) * helmet_head_inverse_rest
        if head_motion.origin.distance_to(helmet_motion.origin) > 0.0002 or \
                not head_motion.basis.is_equal_approx(helmet_motion.basis):
            _fail("The separately skinned helmet stopped following head motion")
            return
        if not robe_rig.get_bone_global_pose(robe_hip).is_equal_approx(rig.get_bone_global_pose(robe_hip)):
            _fail("The robe's hip followed a different pose from the body")
            return
        var robe_offset := robe_rig.get_bone_global_pose(robe_drape).origin.distance_to(
            rig.get_bone_global_pose(robe_drape).origin)
        robe_moves = robe_moves or robe_offset > 0.02
    if not left_leads or not right_leads or not hand_moves:
        _fail("601 walk failed to alternate its steps and move its arm")
        return
    if not robe_moves:
        _fail("The robe's drape did not follow its separate walk pose")
        return

    _key(scene, KEY_SPACE)
    var paused_pose := rig.get_bone_global_pose(left_ankle)
    for frame in 8:
        await process_frame
    if not scene.WalkPaused or not rig.get_bone_global_pose(left_ankle).is_equal_approx(paused_pose):
        _fail("Pausing the 601 walk changed the pose")
        return

    _key(scene, KEY_W)
    if scene.WalkActive or scene.WalkPaused or not scene.IsOriginalCustomizationRest:
        _fail("Returning from the walk did not restore rest mode")
        return
    if robe.get_node_or_null(robe.skeleton) != rig or robe_rig.get_parent() != null:
        _fail("Returning to rest left the robe on its separate walk rig")
        return
    for mesh in parts:
        if not _has_authored_binds(mesh):
            _fail("Body part or hair lost its authored rest bind after the walk")
            return
    if not _has_authored_binds(belt) or not _has_authored_binds(helmet):
        _fail("An appearance 8343 accessory did not return to its authored rest")
        return
    print("PASS original ESO 601 GEN_Walk, appearance 8343 slots and attachments, alternating steps, robe, pause, and rest")
    quit(0)
