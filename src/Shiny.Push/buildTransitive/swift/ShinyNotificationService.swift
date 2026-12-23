import Foundation
import Intents
import UniformTypeIdentifiers
import UserNotifications

// Shiny.Push stock Notification Service Extension.
//
// iOS hands every alert push carrying "mutable-content": 1 to this extension before showing it. It looks for an
// image URL in the payload, downloads it and attaches it to the notification. Whatever goes wrong (no URL, a failed
// or oversized download, an unsupported type, the ~30 second budget running out) the original notification is
// still delivered - an extension that never calls the content handler makes iOS drop the push's rich content.
//
// A push carrying shiny.sender.id and shiny.sender.name becomes a communication notification: an incoming
// INSendMessageIntent (sender avatar from shiny.sender.image, conversation from shiny.conversation.id / .title) is
// donated and the content is updated from it. iOS only accepts that with the communication notifications entitlement
// on the app (ShinyPushCommunication=true); when it refuses, the notification goes out as an ordinary one.
//
// Configured from the extension's Info.plist, which Shiny.Push.targets writes from MSBuild properties:
//   ShinyPushImageKeys      array of payload keys checked in order; a dotted key walks nested dictionaries
//   ShinyPushImageMaxBytes  largest download attached (iOS's own limits: 10 MB images, 5 MB audio, 50 MB video)
@objc(ShinyNotificationService)
class ShinyNotificationService: UNNotificationServiceExtension {

    static let defaultKeys = ["image", "image-url", "imageUrl", "attachment-url", "fcm_options.image"]

    // a conversation avatar is shown at a few dozen points - anything bigger is not worth the extension's memory
    static let maxAvatarBytes: Int64 = 1024 * 1024

    private let lock = NSLock()
    private let group = DispatchGroup()
    private var contentHandler: ((UNNotificationContent) -> Void)?
    private var content: UNMutableNotificationContent?
    private var conversation: ShinyConversation?
    private var avatar: Data?
    private var tasks: [URLSessionTask] = []

    override func didReceive(_ request: UNNotificationRequest, withContentHandler contentHandler: @escaping (UNNotificationContent) -> Void) {
        guard let content = request.content.mutableCopy() as? UNMutableNotificationContent else {
            contentHandler(request.content)
            return
        }
        self.contentHandler = contentHandler
        self.content = content
        self.conversation = Self.conversation(in: content.userInfo)

        if let url = Self.imageUrl(in: content.userInfo, keys: Self.configuredKeys()) {
            let maxBytes = Self.configuredMaxBytes()
            self.group.enter()
            let task = URLSession.shared.downloadTask(with: url) { [weak self] location, response, error in
                guard let self = self else { return }
                if let location = location, error == nil,
                   let attachment = Self.attachment(from: location, response: response, url: url, maxBytes: maxBytes) {
                    self.lock.lock()
                    self.content?.attachments.append(attachment)
                    self.lock.unlock()
                }
                self.group.leave()
            }
            self.tasks.append(task)
        }

        if let avatarUrl = self.conversation?.senderImage {
            self.group.enter()
            let task = URLSession.shared.downloadTask(with: avatarUrl) { [weak self] location, response, error in
                guard let self = self else { return }
                if let location = location, error == nil {
                    let data = Self.avatarData(from: location, response: response, maxBytes: Self.maxAvatarBytes)
                    self.lock.lock()
                    self.avatar = data
                    self.lock.unlock()
                }
                self.group.leave()
            }
            self.tasks.append(task)
        }

        self.group.notify(queue: .global()) { [weak self] in
            self?.deliver()
        }
        self.tasks.forEach { $0.resume() }
    }

    override func serviceExtensionTimeWillExpire() {
        self.tasks.forEach { $0.cancel() }
        self.deliver()
    }

    // called when the downloads finish and on expiry, in either order - only the first one reaches iOS
    private func deliver() {
        self.lock.lock()
        let handler = self.contentHandler
        let content = self.content
        let conversation = self.conversation
        let avatar = self.avatar
        self.contentHandler = nil
        self.lock.unlock()

        guard let handler = handler, let content = content else { return }
        if let conversation = conversation {
            handler(Self.communicationContent(content, conversation: conversation, avatar: avatar))
        } else {
            handler(content)
        }
    }

    // MARK: communication notifications

    struct ShinyConversation {
        let senderId: String
        let senderName: String
        let senderImage: URL?
        let senderHandle: String?
        let conversationId: String
        let conversationTitle: String?
    }

    static let senderIdKey = "shiny.sender.id"
    static let senderNameKey = "shiny.sender.name"
    static let senderImageKey = "shiny.sender.image"
    static let senderHandleKey = "shiny.sender.handle"
    static let conversationIdKey = "shiny.conversation.id"
    static let conversationTitleKey = "shiny.conversation.title"

    // the same keys and rules as Shiny.Push's PushConversation.Find
    static func conversation(in userInfo: [AnyHashable: Any]) -> ShinyConversation? {
        func text(_ key: String) -> String? {
            let value = (userInfo[key] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines)
            return value?.isEmpty == false ? value : nil
        }
        guard let id = text(senderIdKey), let name = text(senderNameKey) else { return nil }

        var image: URL? = nil
        if let value = text(senderImageKey), let url = URL(string: value),
           let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http" {
            image = url
        }
        return ShinyConversation(
            senderId: id,
            senderName: name,
            senderImage: image,
            senderHandle: text(senderHandleKey),
            conversationId: text(conversationIdKey) ?? id,
            conversationTitle: text(conversationTitleKey)
        )
    }

    // an @ is an email address, phone number characters a phone number, anything else an app handle
    static func personHandle(_ handle: String?, senderId: String) -> INPersonHandle {
        guard let value = handle else {
            return INPersonHandle(value: senderId, type: .unknown)
        }
        if value.contains("@") {
            return INPersonHandle(value: value, type: .emailAddress)
        }
        let phoneCharacters = CharacterSet(charactersIn: "0123456789+-.() ")
        let isPhone = value.unicodeScalars.allSatisfy { phoneCharacters.contains($0) } &&
            value.unicodeScalars.contains { CharacterSet.decimalDigits.contains($0) }
        return INPersonHandle(value: value, type: isPhone ? .phoneNumber : .unknown)
    }

    static func makeIntent(_ conversation: ShinyConversation, body: String, avatar: Data?) -> INSendMessageIntent {
        let sender = INPerson(
            personHandle: personHandle(conversation.senderHandle, senderId: conversation.senderId),
            nameComponents: nil,
            displayName: conversation.senderName,
            image: avatar.map { INImage(imageData: $0) },
            contactIdentifier: nil,
            customIdentifier: conversation.senderId,
            isMe: false,
            suggestionType: .none
        )
        return INSendMessageIntent(
            recipients: nil,
            outgoingMessageType: .outgoingMessageText,
            content: body,
            speakableGroupName: conversation.conversationTitle.map { INSpeakableString(spokenPhrase: $0) },
            conversationIdentifier: conversation.conversationId,
            serviceName: nil,
            sender: sender,
            attachments: nil
        )
    }

    static func communicationContent(_ content: UNMutableNotificationContent, conversation: ShinyConversation, avatar: Data?) -> UNNotificationContent {
        let intent = makeIntent(conversation, body: content.body, avatar: avatar)
        let interaction = INInteraction(intent: intent, response: nil)
        interaction.direction = .incoming
        // the donation only feeds suggestions and Focus - the update below doesn't wait for it
        interaction.donate(completion: nil)

        do {
            return try content.updating(from: intent)
        } catch {
            // no communication notifications entitlement (or NSUserActivityTypes) - deliver it as an ordinary notification
            return content
        }
    }

    static func avatarData(from location: URL, response: URLResponse?, maxBytes: Int64) -> Data? {
        if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
            return nil
        }
        let size = (try? FileManager.default.attributesOfItem(atPath: location.path)[.size] as? NSNumber)?.int64Value ?? 0
        if size == 0 || size > maxBytes {
            return nil
        }
        return try? Data(contentsOf: location)
    }

    static func configuredKeys() -> [String] {
        if let keys = Bundle.main.object(forInfoDictionaryKey: "ShinyPushImageKeys") as? [String], !keys.isEmpty {
            return keys
        }
        return defaultKeys
    }

    static func configuredMaxBytes() -> Int64 {
        if let value = Bundle.main.object(forInfoDictionaryKey: "ShinyPushImageMaxBytes") as? NSNumber, value.int64Value > 0 {
            return value.int64Value
        }
        return 10 * 1024 * 1024
    }

    static func imageUrl(in userInfo: [AnyHashable: Any], keys: [String]) -> URL? {
        for key in keys {
            if let value = lookup(userInfo, path: key.split(separator: ".").map(String.init)),
               let url = URL(string: value.trimmingCharacters(in: .whitespacesAndNewlines)),
               let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http" {
                return url
            }
        }
        return nil
    }

    private static func lookup(_ dictionary: [AnyHashable: Any], path: [String]) -> String? {
        guard let first = path.first, let value = dictionary[first] else { return nil }
        if path.count == 1 {
            return value as? String
        }
        guard let nested = value as? [AnyHashable: Any] else { return nil }
        return lookup(nested, path: Array(path.dropFirst()))
    }

    static func attachment(from location: URL, response: URLResponse?, url: URL, maxBytes: Int64) -> UNNotificationAttachment? {
        if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
            return nil
        }
        let size = (try? FileManager.default.attributesOfItem(atPath: location.path)[.size] as? NSNumber)?.int64Value ?? 0
        if size == 0 || size > maxBytes {
            return nil
        }

        // iOS picks the attachment type from the file extension, and the downloaded temp file has none
        var type: UTType? = nil
        if let mime = response?.mimeType {
            type = UTType(mimeType: mime)
        }
        if type == nil || type == .data || type == .item, !url.pathExtension.isEmpty {
            type = UTType(filenameExtension: url.pathExtension)
        }
        guard let resolved = type, let ext = resolved.preferredFilenameExtension else {
            return nil
        }

        let file = FileManager.default.temporaryDirectory
            .appendingPathComponent(UUID().uuidString)
            .appendingPathExtension(ext)
        do {
            try FileManager.default.moveItem(at: location, to: file)
            return try UNNotificationAttachment(
                identifier: "shiny-push-image",
                url: file,
                options: [UNNotificationAttachmentOptionsTypeHintKey: resolved.identifier]
            )
        } catch {
            try? FileManager.default.removeItem(at: file)
            return nil
        }
    }
}
