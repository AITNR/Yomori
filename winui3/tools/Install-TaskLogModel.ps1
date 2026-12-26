# Historical command retained only to explain how to install a current model.
param([string]$AppDirectory, [string]$Model, [string]$Tokenizer, [string]$VulkanDirectory)

throw '此脚本只适用于旧版模型暂存。请在新版 Yomori 的「设置 → 数据与日志 → 导入 GPU 日志模型」中直接选择 MiniMind3 Q4_0、Vulkan INT8、MiniYuanYuan 15f 或 16e Q8 的原发布 ZIP。'
