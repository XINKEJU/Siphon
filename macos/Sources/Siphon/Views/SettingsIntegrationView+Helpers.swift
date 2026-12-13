import SwiftUI

extension IntegrationSettingsView {

    func reloadWebhooks() {
        webhooks = WebhookManager.shared.endpoints
    }

}
