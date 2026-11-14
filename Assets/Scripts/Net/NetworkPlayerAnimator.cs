using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>触发型动画编号（联机 M2）：RPC 只传一个 byte，避免字符串开销</summary>
public static class PlayerAnimId
{
    public const byte Fire = 1;
    public const byte Reload = 2;
    public const byte Hit = 3;
    public const byte Death = 4;
    public const byte Throw = 5;
}

/// <summary>
/// 远程玩家动画同步（联机 M1/M2）。
/// M1：拥有者每帧采样 Animator 的移动参数（Speed/ForwardSpeed/StrafeSpeed/AnimSpeed/IsRun/Grounded），
///     经 NetworkVariable 复制，远程端 LateUpdate 回写 Animator——这些参数原本由 PlayerController.LateUpdate 驱动，
///     而远程玩家的 PlayerController 被禁用，必须由网络复制接管，否则远程角色会以 Idle 姿态滑行。
/// M2：补触发型动画（射击/换弹/受击/死亡/投掷）。触发器是"一次性事件"，不能用 NetworkVariable 表达
///     （值相同就不复制、丢包即永久丢失），必须走可靠 RPC —— 这是状态同步与事件同步的经典分工。
/// 联机学习点：状态用 NetworkVariable（可丢、可收敛），事件用 Rpc（必须到达、只播一次）。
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

    /// <summary>收到的触发型动画 RPC 次数（调试/自动化验收观测用，不参与玩法）</summary>
    public int TriggerCount { get; private set; }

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

    /// <summary>本地立即播放某个触发动画（不做网络发送）</summary>
    public void PlayTriggerLocal(byte animId)
    {
        if (_animator == null) return;
        switch (animId)
        {
            case PlayerAnimId.Fire: _animator.SetTrigger("Fire"); break;
            case PlayerAnimId.Reload: _animator.SetTrigger("Reload"); break;
            case PlayerAnimId.Hit: _animator.SetTrigger("Hit"); break;
            case PlayerAnimId.Death: _animator.SetTrigger("Died"); break;
            case PlayerAnimId.Throw: _animator.SetTrigger("Toss"); break;
        }
    }

    /// <summary>
    /// 服务器广播触发动画。exceptClientId 用于排除"已经在本地播过"的拥有者（如开枪者本人），
    /// 避免同一动画被本地的立即播放和 RPC 各触发一次（会看到动作抖动重播）。
    /// </summary>
    public void BroadcastTrigger(byte animId, ulong exceptClientId)
    {
        if (!IsSpawned) return;
        if (!IsServer)
        {
            PlayTriggerLocal(animId);   // 非服务器端只能本地播，不能发 RPC
            return;
        }

        var nm = NetworkManager.Singleton;
        if (nm == null) return;
        var targets = new List<ulong>();
        foreach (var id in nm.ConnectedClientsIds)
            if (id != exceptClientId)
                targets.Add(id);
        if (targets.Count == 0) return;

        TriggerAnimClientRpc(animId, new ClientRpcParams
        {
            Send = new ClientRpcSendParams { TargetClientIds = targets }
        });
    }

    /// <summary>触发动画广播落地（各端播放；换弹开始音效由客户端在此补播，主机侧由服务器结算处播放）</summary>
    [ClientRpc]
    private void TriggerAnimClientRpc(byte animId, ClientRpcParams rpcParams = default)
    {
        TriggerCount++;
        PlayTriggerLocal(animId);

        // 换弹音效：主机在服务器结算处已播过，纯客户端在此补播（避免主机双响）
        if (animId == PlayerAnimId.Reload && !IsServer)
            GameEvents.RaiseReloadStart();
    }
}
