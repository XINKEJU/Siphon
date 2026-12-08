# -*- coding: utf-8 -*-
"""D7: 把新增 i18n 键补齐到 _locales 下全部 locale 文件。
主要 12 语言给真实翻译，其余 locale 复制 en 文案（chrome 缺键本来也回退 en，
但按审计要求把每个 locale 文件补齐）。运行：python add_i18n_keys.py
"""
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
LOCALES_DIR = os.path.join(HERE, "_locales")

# 新增的 10 个键（win_ 前缀，与现有键集结构一致）
KEYS = [
    "win_videoBtnTitle",
    "win_videoBtnClose",
    "win_videoSent",
    "win_videoFail",
    "win_videoToggle",
    "win_foundTitle",
    "win_foundBody",
    "win_batchQueued",
    "win_batchProgress",
    "win_batchDone",
]

T = {
    "en": [
        "Send this video to Siphon",
        "Hide this button (re-enable it in the extension popup)",
        "Video sent to Siphon",
        "Send failed: {0}",
        "Show floating video button on pages with videos",
        "Siphon found a downloadable resource",
        "{0} — click the floating video button or right-click to send it to Siphon.",
        "Queued {0} link(s), sending up to 4 at a time",
        "Sending: {0}/{1} done, {2} failed ({3} active, {4} pending)",
        "Batch complete: {0}/{1} sent",
    ],
    "zh_CN": [
        "用 Siphon 下载此视频",
        "隐藏浮钮（可在扩展弹窗中重新开启）",
        "视频已发送到 Siphon",
        "发送失败：{0}",
        "在包含视频的页面上显示视频浮钮",
        "Siphon 发现可下载资源",
        "{0}——点击视频浮钮或右键发送到 Siphon。",
        "已加入队列 {0} 个链接，最多 4 路并发发送",
        "发送中：{0}/{1} 完成，{2} 失败（{3} 个进行中，{4} 个排队）",
        "批量发送完成：{0}/{1} 成功",
    ],
    "zh_TW": [
        "用 Siphon 下載此影片",
        "隱藏浮動按鈕（可在擴充功能彈出視窗中重新開啟）",
        "影片已傳送到 Siphon",
        "傳送失敗：{0}",
        "在包含影片的頁面上顯示影片浮動按鈕",
        "Siphon 發現可下載的資源",
        "{0}——點擊影片浮動按鈕或右鍵傳送到 Siphon。",
        "已加入佇列 {0} 個連結，最多 4 路並行傳送",
        "傳送中：{0}/{1} 完成，{2} 失敗（{3} 個進行中，{4} 個排隊）",
        "批次傳送完成：{0}/{1} 成功",
    ],
    "ru": [
        "Отправить это видео в Siphon",
        "Скрыть кнопку (можно снова включить во всплывающем окне расширения)",
        "Видео отправлено в Siphon",
        "Ошибка отправки: {0}",
        "Показывать плавающую кнопку на страницах с видео",
        "Siphon нашёл загружаемый ресурс",
        "{0} — нажмите плавающую кнопку видео или правую кнопку мыши, чтобы отправить в Siphon.",
        "В очередь добавлено {0} ссылок, одновременно отправляется до 4",
        "Отправка: {0}/{1} готово, {2} с ошибкой ({3} активно, {4} в очереди)",
        "Пакетная отправка завершена: {0}/{1} отправлено",
    ],
    "de": [
        "Dieses Video an Siphon senden",
        "Diese Schaltfläche ausblenden (im Popup der Erweiterung wieder aktivierbar)",
        "Video an Siphon gesendet",
        "Senden fehlgeschlagen: {0}",
        "Schwebende Videoschaltfläche auf Seiten mit Videos anzeigen",
        "Siphon hat eine herunterladbare Ressource gefunden",
        "{0} — klicken Sie auf die schwebende Videoschaltfläche oder rechtsklicken Sie, um es an Siphon zu senden.",
        "{0} Link(s) in die Warteschlange gestellt, gleichzeitig bis zu 4",
        "Senden: {0}/{1} fertig, {2} fehlgeschlagen ({3} aktiv, {4} wartend)",
        "Stapelversand abgeschlossen: {0}/{1} gesendet",
    ],
    "fr": [
        "Envoyer cette vidéo vers Siphon",
        "Masquer ce bouton (réactivable dans la fenêtre de l'extension)",
        "Vidéo envoyée à Siphon",
        "Échec de l'envoi : {0}",
        "Afficher le bouton vidéo flottant sur les pages contenant des vidéos",
        "Siphon a trouvé une ressource téléchargeable",
        "{0} — cliquez sur le bouton vidéo flottant ou faites un clic droit pour l'envoyer à Siphon.",
        "{0} lien(s) mis en file d'attente, envoi jusqu'à 4 en parallèle",
        "Envoi : {0}/{1} terminés, {2} échoués ({3} actifs, {4} en attente)",
        "Envoi par lot terminé : {0}/{1} envoyés",
    ],
    "ja": [
        "この動画を Siphon に送る",
        "このボタンを隠す（拡張機能ポップアップで再表示できます）",
        "動画を Siphon に送信しました",
        "送信に失敗しました：{0}",
        "動画を含むページにフローティングボタンを表示する",
        "Siphon がダウンロード可能なリソースを検出しました",
        "{0} — 動画のフローティングボタンをクリックするか、右クリックで Siphon に送信してください。",
        "{0} 件のリンクをキューに追加しました（同時送信は最大 4 件）",
        "送信中：{0}/{1} 完了、{2} 件失敗（{3} 件実行中、{4} 件待機）",
        "一括送信が完了しました：{0}/{1} 件送信",
    ],
    "ko": [
        "이 동영상을 Siphon으로 보내기",
        "이 버튼 숨기기(확장 프로그램 팝업에서 다시 켤 수 있음)",
        "동영상을 Siphon으로 보냈습니다",
        "보내기 실패: {0}",
        "동영상이 있는 페이지에 플로팅 동영상 버튼 표시",
        "Siphon에서 다운로드 가능한 리소스를 발견했습니다",
        "{0} — 플로팅 동영상 버튼을 클릭하거나 마우스 오른쪽 버튼으로 클릭하여 Siphon으로 보내세요.",
        "{0}개의 링크를 대기열에 추가했습니다(동시에 최대 4개 전송)",
        "전송 중: {0}/{1} 완료, {2}개 실패({3}개 진행 중, {4}개 대기)",
        "일괄 전송 완료: {0}/{1}개 전송됨",
    ],
    "es": [
        "Enviar este vídeo a Siphon",
        "Ocultar este botón (se puede reactivar en la ventana emergente de la extensión)",
        "Vídeo enviado a Siphon",
        "Error al enviar: {0}",
        "Mostrar botón flotante de vídeo en páginas con vídeos",
        "Siphon encontró un recurso descargable",
        "{0}: haz clic en el botón flotante de vídeo o haz clic derecho para enviarlo a Siphon.",
        "{0} enlace(s) en cola, enviando hasta 4 a la vez",
        "Enviando: {0}/{1} completados, {2} fallidos ({3} activos, {4} en espera)",
        "Envío por lotes completado: {0}/{1} enviados",
    ],
    "es_419": [
        "Enviar este video a Siphon",
        "Ocultar este botón (se puede reactivar en la ventana emergente de la extensión)",
        "Video enviado a Siphon",
        "Error al enviar: {0}",
        "Mostrar botón flotante de video en páginas con videos",
        "Siphon encontró un recurso descargable",
        "{0}: haz clic en el botón flotante de video o haz clic derecho para enviarlo a Siphon.",
        "{0} enlace(s) en cola, enviando hasta 4 a la vez",
        "Enviando: {0}/{1} completados, {2} con error ({3} activos, {4} en espera)",
        "Envío por lotes completado: {0}/{1} enviados",
    ],
    "pt_BR": [
        "Enviar este vídeo para o Siphon",
        "Ocultar este botão (pode ser reativado no popup da extensão)",
        "Vídeo enviado ao Siphon",
        "Falha no envio: {0}",
        "Mostrar botão flutuante de vídeo em páginas com vídeos",
        "O Siphon encontrou um recurso para download",
        "{0} — clique no botão flutuante de vídeo ou clique com o botão direito para enviar ao Siphon.",
        "{0} link(s) na fila, enviando até 4 por vez",
        "Enviando: {0}/{1} concluídos, {2} com falha ({3} ativos, {4} na fila)",
        "Envio em lote concluído: {0}/{1} enviados",
    ],
    "pt_PT": [
        "Enviar este vídeo para o Siphon",
        "Ocultar este botão (pode ser reativado no popup da extensão)",
        "Vídeo enviado ao Siphon",
        "Falha ao enviar: {0}",
        "Mostrar botão flutuante de vídeo em páginas com vídeos",
        "O Siphon encontrou um recurso transferível",
        "{0} — clique no botão flutuante de vídeo ou clique com o botão direito para enviar ao Siphon.",
        "{0} link(s) em fila, a enviar até 4 de cada vez",
        "A enviar: {0}/{1} concluídos, {2} com falha ({3} ativos, {4} em fila)",
        "Envio em lote concluído: {0}/{1} enviados",
    ],
}


def main():
    changed = 0
    for name in sorted(os.listdir(LOCALES_DIR)):
        path = os.path.join(LOCALES_DIR, name, "messages.json")
        if not os.path.isfile(path):
            continue
        with open(path, encoding="utf-8") as fh:
            data = json.load(fh)

        missing = [k for k in KEYS if k not in data]
        if not missing:
            continue

        source = T.get(name, T["en"])
        for i, key in enumerate(KEYS):
            if key in data:
                continue
            data[key] = {"message": source[i]}

        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(data, fh, ensure_ascii=False, indent=2)
            fh.write("\n")
        changed += 1
        print(f"{name}: +{len(missing)} keys")

    print(f"done, {changed} locale files updated")


if __name__ == "__main__":
    main()
