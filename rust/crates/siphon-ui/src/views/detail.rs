//! 进度详情窗口：展示单个任务的全部字段 + BT 种子详情。
//!
//! 与任务表的关系：任务表负责「一眼看全 + 批量操作」，详情窗口负责「一个任务
//! 看透」。BT 的 `live:false` 是如实状态（会话不过夜），这里必须显示出来，不能
//! 编一份空文件清单冒充「种子没有文件」。

use egui::Ui;

use siphon_api::control::{TaskView, TorrentDetail};

use crate::format;
use crate::model::UiState;

/// 详情窗口的纯数据投影。绘制层不持有后端句柄，app 层每帧填入。
pub struct DetailData<'a> {
    pub task: &'a TaskView,
    pub torrent: Option<&'a TorrentDetail>,
}

pub fn show(ui: &mut Ui, state: &mut UiState, data: Option<DetailData<'_>>) {
    if state.detail.is_none() {
        return;
    }
    let mut open = true;
    let title = data
        .as_ref()
        .map(|d| format!("任务详情 — {}", short_name(&d.task.name)))
        .unwrap_or_else(|| "任务详情".to_string());
    let _response = egui::Window::new(title)
        .open(&mut open)
        .collapsible(false)
        .resizable(true)
        .default_size([560.0, 520.0])
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            let Some(data) = data else {
                ui.label("任务已不存在（可能已被移除）");
                return;
            };
            let task = data.task;
            egui::Grid::new("detail-fields")
                .num_columns(2)
                .spacing([10.0, 6.0])
                .show(ui, |ui| {
                    field(ui, "状态", format::state_label(&task.state));
                    field(ui, "分类 / 队列", format::category_label(&task.queue));
                    field(ui, "已下载", format::bytes(task.downloaded));
                    field(ui, "总大小", format::bytes(task.total));
                    field(ui, "速度", format::speed(task.speed));
                    field(
                        ui,
                        "剩余时间",
                        format::eta(task.downloaded, task.total, task.speed),
                    );
                    field(ui, "连接数", task.peers.to_string());
                    field(ui, "优先级", task.priority.to_string());
                    field(ui, "保存位置", task.destination.as_deref().unwrap_or("—"));
                    field(ui, "任务 ID", &task.id);
                });

            ui.add_space(8.0);
            ui.label("进度");
            ui.add(
                egui::ProgressBar::new(format::progress(task.downloaded, task.total))
                    .show_percentage()
                    .animate(task.state == "active"),
            );
            if let Some(error) = &task.error {
                ui.add_space(6.0);
                ui.colored_label(egui::Color32::from_rgb(200, 60, 60), error);
            }

            ui.add_space(8.0);
            ui.label("链接");
            ui.label(&task.url).on_hover_text(&task.url);

            if let Some(torrent) = data.torrent {
                show_torrent(ui, torrent);
            }
        });
    // 用户点了窗口的 ×：只关窗口，不动任务。
    if !open {
        state.detail = None;
    }
}

fn field(ui: &mut Ui, label: &str, value: impl AsRef<str>) {
    ui.label(label);
    ui.label(value.as_ref());
    ui.end_row();
}

fn short_name(name: &str) -> &str {
    const MAX: usize = 24;
    if name.chars().count() <= MAX {
        return name;
    }
    // 标题只是可读性装饰，按字节截断不会破坏 UTF-8 边界处的安全性（egui 用
    // &str），这里只用 char 边界切。
    let end = name
        .char_indices()
        .nth(MAX)
        .map(|(i, _)| i)
        .unwrap_or(name.len());
    &name[..end]
}

fn show_torrent(ui: &mut Ui, torrent: &TorrentDetail) {
    ui.separator();
    ui.heading("种子详情");
    if !torrent.live {
        ui.colored_label(
            egui::Color32::from_rgb(200, 140, 40),
            "BT 会话已重启：文件列表与 peer 数不可用（任务本身仍在）",
        );
    }
    egui::Grid::new("torrent-fields")
        .num_columns(2)
        .spacing([10.0, 6.0])
        .show(ui, |ui| {
            field(ui, "总大小", format::bytes(torrent.total_size));
            field(ui, "已下载", format::bytes(torrent.downloaded));
            field(ui, "已上传", format::bytes(torrent.uploaded));
            field(ui, "下载速度", format::speed(torrent.download_speed));
            field(ui, "上传速度", format::speed(torrent.upload_speed));
            field(
                ui,
                "做种 / 下载者",
                format!("{} / {}", torrent.seeders, torrent.leechers),
            );
            field(ui, "分享率", format!("{:.2}", torrent.share_ratio));
            field(
                ui,
                "顺序下载",
                if torrent.is_sequential { "是" } else { "否" },
            );
        });

    if !torrent.files.is_empty() {
        ui.add_space(6.0);
        ui.label(format!("文件（{} 项）", torrent.files.len()));
        egui::ScrollArea::vertical()
            .max_height(180.0)
            .show(ui, |ui| {
                for file in &torrent.files {
                    ui.horizontal(|ui| {
                        ui.label(if file.selected { "☑" } else { "☐" });
                        ui.label(&file.path);
                        ui.label(format::bytes(file.completed));
                        ui.label("/");
                        ui.label(format::bytes(file.length));
                    });
                }
            });
    }

    ui.add_space(6.0);
    ui.label(format!("Info Hash：{}", torrent.info_hash));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn short_name_keeps_utf8_boundaries() {
        assert_eq!(short_name("short.txt"), "short.txt");
        let long = "这是一个非常非常长的中文文件名用于测试截断边界.zip";
        let clipped = short_name(long);
        assert!(clipped.chars().count() <= 24);
        assert!(long.starts_with(clipped));
    }
}
