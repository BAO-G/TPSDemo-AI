using Unity.Cinemachine;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 玩家网络初始化（联机 M1）：按 Owner 身份装配玩家实例。
/// 本地玩家（IsOwner=true）：标记为本地玩家、把 TPSCamera 绑到自己的 CameraTarget、保留全部操控脚本；
/// 远程玩家（replica）：禁用输入与操控脚本——位置由 ClientNetworkTransform 同步、
/// 动画由 NetworkPlayerAnimator 同步，避免远程玩家响应本机键鼠。
/// 联机学习点：NGO 中"谁有权操控"由 NetworkObject 的 OwnerClientId 决定，
/// 每个客户端只对 IsOwner 的实例启用输入，这是所有联网游戏的第一条装配规则。
/// </summary>
public class PlayerNetworkSetup : NetworkBehaviour
{
    public override void OnNetworkSpawn()
    {
        var identity = GetComponent<PlayerIdentity>();
        if (identity != null)
        {
            identity.PlayerId = (int)OwnerClientId;
            identity.SetLocalPlayer(IsOwner);   // 注册表据此识别"本地玩家"（HUD/暂停菜单只认它）
        }

        if (IsOwner)
        {
            EnableLocalControl();
            BindLocalCamera();
        }
        else
        {
            DisableRemoteControl();
        }
    }

    public override void OnNetworkDespawn()
    {
        var identity = GetComponent<PlayerIdentity>();
        if (identity != null)
            identity.SetLocalPlayer(false);

        // 本地玩家离开后清空相机目标，避免 Cinemachine 追踪已销毁对象刷警告
        if (IsOwner)
        {
            var camGo = GameObject.Find("TPSCamera");
            if (camGo != null)
            {
                var cam = camGo.GetComponent<CinemachineCamera>();
                if (cam != null)
                {
                    cam.Target.TrackingTarget = null;
                    cam.Target.LookAtTarget = null;
                }
            }
        }
    }

    /// <summary>本地玩家：启用输入组件（预制体默认关闭输入，避免远程副本短暂启用造成的设备抖动）</summary>
    private void EnableLocalControl()
    {
        var playerInput = GetComponent<PlayerInput>();
        if (playerInput != null) playerInput.enabled = true;
        var handler = GetComponent<PlayerInputHandler>();
        if (handler != null) handler.enabled = true;
    }

    /// <summary>
    /// 把场景内的 TPSCamera（Cinemachine 3.x）追踪目标改为本地玩家。
    /// 场景里的相机是共享的，玩家改为运行时生成后必须在出生时重绑；
    /// CinemachineCamera.Target 是公开字段结构（TrackingTarget/LookAtTarget）。
    /// </summary>
    private void BindLocalCamera()
    {
        var camGo = GameObject.Find("TPSCamera");
        if (camGo == null) return;
        var cam = camGo.GetComponent<CinemachineCamera>();
        if (cam == null) return;

        var cameraTarget = transform.Find("CameraTarget");
        var followTarget = cameraTarget != null ? cameraTarget : transform;
        cam.Target.TrackingTarget = followTarget;
        // 与改动前保持一致：注视点同样是 CameraTarget 子物体（不是脚底根节点）
        cam.Target.LookAtTarget = followTarget;
    }

    /// <summary>远程玩家：关闭输入与操控（保留 Animator/血量/表现组件）</summary>
    private void DisableRemoteControl()
    {
        Disable(GetComponent<PlayerInput>());          // Input System 的输入组件
        Disable(GetComponent<PlayerInputHandler>());
        Disable(GetComponent<PlayerController>());
        Disable(GetComponent<PlayerADSController>());
        Disable(GetComponent<PlayerCoverController>());
        Disable(GetComponent<WeaponManager>());
        Disable(GetComponent<GrenadeThrower>());

        // 相机/武器摆动属于本地视角表现，远程玩家不启用
        foreach (var hb in GetComponentsInChildren<HeadBob>(true)) Disable(hb);
        foreach (var ws in GetComponentsInChildren<WeaponSway>(true)) Disable(ws);
    }

    private static void Disable(MonoBehaviour mb)
    {
        if (mb != null) mb.enabled = false;
    }
}
