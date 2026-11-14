using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 构建版自动化测试入口（联机 M1）：只有在命令行带 -host / -join 参数时，
/// 主菜单才直接加载游戏场景，跳过手动点开始——用于"编辑器 Host + 独立构建 Join"的双实例验证。
/// 不带参数时行为与原来完全一致（正常玩家从主菜单进入）。
/// </summary>
public class CommandLineAutoStart : MonoBehaviour
{
    [SerializeField] private string gameplaySceneName = "SampleScene";

    private void Start()
    {
        var args = System.Environment.GetCommandLineArgs();
        foreach (var arg in args)
        {
            if (arg == "-host" || arg == "-join")
            {
                SceneManager.LoadScene(gameplaySceneName);
                return;
            }
        }
    }
}
