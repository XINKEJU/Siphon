// 生成 Rust 版应用图标：把满铺的源图裁成 macOS HIG 规范的圆角矩形（squircle）。
//
// 为什么需要这一步：仓库里的 `macos/Resources/AppIcon-1024.png` 是**满铺方形**
// （四角不透明、没有留白）。macOS 不会替应用图标自动加圆角，full-bleed 的方形
// 放进 Dock 会比邻居图标大一圈、且四角是尖的。
//
// HIG 的图标网格：1024 画布，应用本体占 824×824 居中，圆角约等于本体边长的
// 22.5%。本脚本按这个比例裁切并留出透明边距，箭头随之等比缩小。
//
// 用法：
//   swiftc -O rust/scripts/make-icon.swift -o /tmp/make-icon
//   /tmp/make-icon <源 png> <输出 png> [画布边长] [本体边长]
//
// 打包脚本 `package-macos.sh` 调它产出 `rust/assets/icon.png`，再用 iconutil
// 转成 `rust/assets/AppIcon.icns`。

import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data(("make-icon: \(message)\n").utf8))
    exit(1)
}

let args = CommandLine.arguments
guard args.count >= 3 else {
    fail("用法：make-icon <源 png> <输出 png> [画布边长] [本体边长]")
}
let sourcePath = args[1]
let outputPath = args[2]
let canvas = args.count > 3 ? Int(args[3]) ?? 1024 : 1024
let body = args.count > 4 ? Int(args[4]) ?? 824 : 824

guard let source = CGImageSourceCreateWithURL(
    URL(fileURLWithPath: sourcePath) as CFURL,
    nil
) else {
    fail("读不到源图：\(sourcePath)")
}
guard let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else {
    fail("源图不是合法图片：\(sourcePath)")
}

let colorSpace = CGColorSpaceCreateDeviceRGB()
guard let context = CGContext(
    data: nil,
    width: canvas,
    height: canvas,
    bitsPerComponent: 8,
    bytesPerRow: 0,
    space: colorSpace,
    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
) else {
    fail("建不出绘图上下文")
}
context.clear(CGRect(x: 0, y: 0, width: canvas, height: canvas))

// 本体居中；圆角按 HIG 取本体的 22.5%。
let inset = Double(canvas - body) / 2.0
let bodyRect = CGRect(x: inset, y: inset, width: Double(body), height: Double(body))
let radius = Double(body) * 0.225
let clip = CGPath(roundedRect: bodyRect, cornerWidth: radius, cornerHeight: radius, transform: nil)

context.saveGState()
context.addPath(clip)
context.clip()
context.interpolationQuality = .high
context.draw(image, in: bodyRect)
context.restoreGState()

guard let output = context.makeImage() else {
    fail("渲染失败")
}
guard let destination = CGImageDestinationCreateWithURL(
    URL(fileURLWithPath: outputPath) as CFURL,
    UTType.png.identifier as CFString,
    1,
    nil
) else {
    fail("写不出目标：\(outputPath)")
}
CGImageDestinationAddImage(destination, output, nil)
guard CGImageDestinationFinalize(destination) else {
    fail("落盘失败：\(outputPath)")
}

print("已生成 \(outputPath)（画布 \(canvas)，本体 \(body)，圆角 \(Int(radius))）")
