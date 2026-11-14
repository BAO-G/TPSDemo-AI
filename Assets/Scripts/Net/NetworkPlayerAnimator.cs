using Unity.Netcode;
using UnityEngine;

/// <summary>
/// 远程玩家动画同步（联机 M1）：拥有者每帧采样 Animator 的移动参数，
/// 经 NetworkVariable 复制到其他端，远程端在 LateUpdate 回写 Animator。
/// 只同步移动类参数（Speed/ForwardSpeed/StrafeSpeed/AnimSpeed/IsRun/Grounded）——
/// 这些参数原本由 PlayerController.LateUpdate 驱动，而远程玩家的 PlayerController 被禁用，
/// 必须由网络复制接管，否则远程角色会以 Idle 姿态滑行。
/// 射击/换弹/受击/死亡等触发型动画留待 M2（与武器同步一起处理）。
/// 联机学习点：状态同步的核心取舍——同步"输入"还是同步"结果"；
/// 这里同步动画参数（结果）而非输入，带宽更省且不需要在远端重跑移动模拟。
/// </summary>
public class NetworkPlayerAnimator : NetworkBehaviour
{
    private readonly NetworkVariable<float> _speed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    private readonly NetworkVariable<float> _forwardSpeed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    private readonly NetworkVariable<float> _strafeSpeed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    private readonly NetworkVariable<float> _animSpeed =
        new NetworkVariable<float>(1f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    private readonly NetworkVariable<bool> _isRun =
        new NetworkVariable<bool>(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    private readonly NetworkVariable<bool> _grounded =
        new NetworkVariable<bool>(true, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

    private Animator _animator;

    private void Awake()
    {
        _animator = GetComponentInChildren<Animator>();
    }

    private void LateUpdate()
    {
        if (!IsSpawned || _animator == null) return;

        if (IsOwner)
        {
            // NetworkVariable 内部做等值检查，未变化不会产生网络流量
            _speed.Value = _animator.GetFloat("Speed");
            _forwardSpeed.Value = _animator.GetFloat("ForwardSpeed");
            _strafeSpeed.Value = _animator.GetFloat("StrafeSpeed");
            _animSpeed.Value = _animator.GetFloat("AnimSpeed");
            _isRun.Value = _animator.GetBool("IsRun");
            _grounded.Value = _animator.GetBool("Grounded");
        }
        else
        {
            _animator.SetFloat("Speed", _speed.Value);
            _animator.SetFloat("ForwardSpeed", _forwardSpeed.Value);
            _animator.SetFloat("StrafeSpeed", _strafeSpeed.Value);
            _animator.SetFloat("AnimSpeed", _animSpeed.Value);
            _animator.SetBool("IsRun", _isRun.Value);
            _animator.SetBool("Grounded", _grounded.Value);
        }
    }
}
