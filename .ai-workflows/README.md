# Windows 验证与产品资料

Git 输入约束由 [仓库检查](../tools/check_repository.py) 执行。[持续集成](../.github/workflows/verify.yml) 运行该检查和业务单测。涉及 WPF 的合入候选用解决方案 Release 构建和渲染测试验证。自动化检查的结果按本轮实际运行记录。

| 改动 | 需要实窗核对时的入口 |
|---|---|
| VBO / GSpot 解析 | 导入代表样例，比较 Dashboard 速度、定位和 TrackMap 轨迹 |
| KML / 轨迹恢复 | 加载后核对地图，触及恢复逻辑时重开会话 |
| 地图投影、跟随或图层 | 选受影响的路线，检查缩放、平移、跨图层和无效点处理 |
| 数据曲线、X 同步 | 多图缩放后核对时间和对齐 |
| 在线连接 | 核对授权的源、断线重连和通道，环境欠缺记待验收 |

[产品流程和模板](product-management/README.md) · [历史来源](SOURCE.md) · [许可证](LICENSE)
