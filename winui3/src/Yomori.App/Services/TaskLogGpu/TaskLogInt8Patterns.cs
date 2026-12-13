namespace Yomori.Services;

// Regex order is part of the classifier-int8.bin input contract.
internal static partial class TaskLogInt8Features
{
    private static readonly (string Name, System.Text.RegularExpressions.Regex Pattern)[] Signals =
    [
        ("action", Pattern(@"已(?:采集|领取|提交|买|兑换|分解|拾取|到账|抵达|送达|进入|结算|收取)|传送完成|交互或拾取|\b(?:collected|claimed|redeemed|submitted|reached|purchased|acquired|advanced|cleared|looted|placed)\b")),
        ("activity", Pattern(@"委托|派遣|公招|基建|进入战斗|战斗结束|副本|领取|拾取|采集|传送|\b(?:battle|loot|reward|mission|round|route|quest|recruitment|raid|item)\b")),
        ("affirmative", Pattern(@"已确认|已核验|已到账|\b(?:confirmed|verified|acknowledged|receipt)\b")),
        ("cancel", Pattern(@"已取消|已跳过|主动停止|手动终止|\b(?:skip(?:ped)?|cancel(?:led|ed)?|manually stopped)\b")),
        ("done", Pattern(@"完成|成功|已结束|全部.{0,10}结束|顺利收尾|\b(?:compl(?:ete|eted)|succeed(?:ed)?|successful(?:ly)?|pass(?:ed)?|finished|all done|end(?:ed)? game)\b")),
        ("failed", Pattern(@"失败|未能|异常|超时|未完成|不足|无法|\b(?:fail(?:ed|ure)?|abort(?:ed)?|timed out|timeout|insufficient|error|unable|cannot)\b")),
        ("history", Pattern(@"上次|历史|回放|此前|模拟|演练|\b(?:previous|history|replay|simulation|dry.run)\b")),
        ("init", Pattern(@"初始化|加载.{0,10}(?:完成|成功)|配置.{0,10}(?:完成|成功)|解析|窗口|启动器|\b(?:initializ\w*|load(?:ed|ing)|window|launcher|bootstrap)\b")),
        ("observed", Pattern(@"^当前界面|检测到|识别到|图像识别|已找到.{0,8}(?:按钮|图标)|\b(?:detected|matching|recognizing|inferred)\b")),
        ("retry", Pattern(@"重试|恢复执行|继续执行|其余.{0,8}继续|回退|\b(?:retry\w*|recover\w*|continu(?:e|ing|es)|fallback)\b")),
        ("scope", Pattern(@"全(?:部|程|流程)|整(?:轮|体|项)|本(?:次|轮|项)|任务|流程|运行|\b(?:all|suite|workflow|task|session|job|run|finished game)\b")),
        ("start", Pattern(@"开始|启动|接管|出队|\b(?:start(?:ed|ing)?|begin|began|running|picked up)\b")),
        ("substep", Pattern(@"子任务|阶段|步骤|节点|模块|识别|截图|按钮|窗口|\b(?:subtask|step|stage|node|phase|queue|module|click|frame)\b")),
        ("technical", Pattern(@"截图|截屏|窗口句柄|识别.{0,12}(?:失败|超时)|匹配.{0,12}(?:失败|超时)|ocr\b|traceback|stack trace|\.(?:cpp|dll|hpp)\b|\b(?:screencap|screenshot|debug|renderer|errno|probe)\b")),
        ("terminal", Pattern(@"终止|退出|不再重试|最终失败|停止运行|异常退出|\b(?:giving up|aborted|terminated|exited|failed game|out of retries)\b")),
        ("waiting", Pattern(@"等待|尚未|准备|预计|即将|将要|若|如果|\b(?:waiting|scheduled|pending|would|could|expected|planned)\b")),
    ];
    private static readonly (string Name, System.Text.RegularExpressions.Regex Pattern)[] Rich =
    [
        ("outcome", Pattern(@"^end (?:failed )?game\b|^total results\b|final result|passed all|all (?:tests|tasks|checks|runs)|(?:全部|全程|整轮).{0,16}(?:完成|成功|通过)|任务(?:执行)?(?:完成|成功)")),
        ("receipt", Pattern(@"成功(?:领取|提交|交付)|已(?:领取|收取|进入|送达)|\b(?:picking up|stashing|looting|collected|claimed|redeemed|delivered)\b")),
        ("move", Pattern(@"^run [a-z][a-z-]+\b|^battle (?:finished|#)\b|^turn # stage #\b|teleport(?:ed)?|^entering\b|传送完成|已到达|^路线")),
        ("machine-node-status", Pattern(@"^指令\s*\[.+?\]\s*节点.{1,140}返回状态|\bPipelineNode\.(?:Starting|Succeeded|Failed)\b|^ocr结果\b")),
        ("phase-work", Pattern(@"^执行step\s*:\s*[0#]+\s*action\s*:|^phase结束$|^frame\s*:\s*[0#]+$|^跳过剧情成功[。！!]?$|^配队信息已更新$|^开始战斗[！!]$")),
        ("assert-terminal", Pattern(@"程序退出|记录结束|任务(?:已)?(?:明确|最终)(?:失败|成功)|(?:cannot|could not).{0,40}aborting")),
        ("business-receipt", Pattern(@"\b(?:received rewards? from [#] projects?|got (?:the )?rewards?|earned [#] (?:items|points)|used [#] stamina|battle results? received|done [#] waves|operation run success: true|combat end|cleared wave)\b|已结算\s*[#]|已领取|战斗结果-完成")),
        ("empty-receipt", Pattern(@"\breceived rewards? from 0 |\b(?:no rewards? (?:received|obtained)|balance unchanged|0 completed waves)\b|未获得奖励|未发生战斗")),
        ("diagnostic-action", Pattern(@"^\[?(?:ocr[_\w]*|screenshot|debug|trace|item detected|click|left_click|find_one|page switch|move mouse back|will pickup|loading template|waiting for templates)\b|窗口句柄|截图重试")),
        ("probe", Pattern(@"could not find desired templates|(?:failed|unable) to (?:detect|log|recognize)|not in list|image shape|监控|调试|识别|截图")),
    ];
}
