import Foundation

// Offline checks for `MDMI18n.t`'s placeholder substitution.
//
// The view layer calls `t("… %@ …", someInt)` in about a dozen places. Passing a
// number to `String(format:)` under `%@` made it dereference the number as an
// object pointer — the settings page for 语言与外观 crashed with EXC_BAD_ACCESS
// at address 0x64 (i.e. 100) while SwiftUI evaluated its body. These checks pin
// the stringify-first behaviour so that cannot come back.
var pass = 0, fail = 0
func check(_ name: String, _ cond: Bool) {
    if cond { pass += 1 } else { fail += 1; print("FAIL: \(name)") }
}

// An unknown key falls back to the key itself, which keeps these assertions
// independent of the active language catalog.
check("int argument becomes text", MDMI18n.t("缩放 %@%%", 100) == "缩放 100%")
check("double argument becomes text", MDMI18n.t("比例 %@", 1.5) == "比例 1.5")
check("bool argument becomes text", MDMI18n.t("开关 %@", true) == "开关 true")
check("string argument passes through", MDMI18n.t("失败：%@", "网络超时") == "失败：网络超时")
check("arguments fill in order", MDMI18n.t("共 %@ 种，其中 %@ 种已校对", 92, 7) == "共 92 种，其中 7 种已校对")
check("no arguments leaves the text alone", MDMI18n.t("没有占位符") == "没有占位符")

check("fill keeps %% literal", MDMI18n.fill("%@%%", with: ["1.5"]) == "1.5%")
check("fill leaves a missing argument's placeholder",
      MDMI18n.fill("a %@ b %@", with: ["x"]) == "a x b %@")
check("fill passes an unknown specifier through",
      MDMI18n.fill("%d 项", with: ["3"]) == "%d 项")
check("fill handles a trailing percent", MDMI18n.fill("增长 5%", with: []) == "增长 5%")

// A regression here is a crash, not a wrong string: the numeric argument used to
// be handed to CoreFoundation as an object pointer.
check("numeric placeholder never reaches String(format:)",
      !MDMI18n.fill("%@", with: ["0"]).isEmpty)

print("PASS: \(pass)  FAIL: \(fail)")
exit(fail == 0 ? 0 : 1)
