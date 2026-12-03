# OCR 模型

本目录包含 AAALC 默认 OCR 模型。

- `ch_PP-OCRv4_det_infer.onnx` 用于文本检测。
- `PP-OCRv6_rec_small.onnx` 用于文本识别，字符表内嵌于 ONNX。文件来自 [RapidOCR v3.10.0](https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx)，SHA-256 为 `6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884`。

模型按 [Apache-2.0](LICENSE-PP-OCR.txt) 分发，本地打包复制模型及其许可证。

桌面设置及支持 `--models` 的 CLI 命令可指定外部目录。页面 OCR 优先加载 `PP-OCRv6_rec_small.onnx`，缺少该文件时可加载 `ch_PP-OCRv4_rec_infer.onnx`。识别模型没有内嵌字符表时，需在同一目录提供 `ppocr_keys_v1.txt`。