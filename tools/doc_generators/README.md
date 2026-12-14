# 文档生成脚本

这些是生成 `docs/` 下对应 Word/Excel 文档的一次性脚本。运行前确保已安装 Python 依赖（`python-docx`、`openpyxl`）。

| 脚本 | 输出 |
|---|---|
| `generate_export_docx_manual.py` | `docs/接口/考勤打卡明细导出接口_操作说明_20261127.docx` |
| `generate_export_xlsx_spec.py` | `docs/接口/考勤打卡明细导出接口_对接说明_20261127.xlsx` |
| `generate_rehire_rules_docx.py` | `docs/使用手册/员工离职停用与跨子公司再入职处理规则_20261202.docx` |

从仓库根目录运行，例如：

```bash
python tools/doc_generators/generate_export_docx_manual.py
```
