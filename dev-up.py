"""根目录转发 shim：dev-up 脚本本体已归位到 `Tools/Dev/dev-up.py`（2026-10-02）。

保留 `python dev-up.py ...` 这一历史入口，避免同步数十处文档引用；
仓库根识别由脚本本体的标志文件向上查找完成，因此从根目录调用仍然正确。
"""

import runpy
import sys
from pathlib import Path

_TARGET = Path(__file__).resolve().parent / "Tools" / "Dev" / "dev-up.py"

if __name__ == "__main__":
    sys.argv[0] = str(_TARGET)
    runpy.run_path(str(_TARGET), run_name="__main__")
else:
    # 诊断脚本只需解析开发数据路径，导入时不能启动服务或解析调用方参数。
    backend_environment = runpy.run_path(str(_TARGET))["backend_environment"]
