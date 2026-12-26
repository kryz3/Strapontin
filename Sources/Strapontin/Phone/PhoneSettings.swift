import StrapontinCore
import SwiftUI

/// Réglages › App web : allumer l'accès, relier un appareil (iPhone, tablette, autre ordinateur) par QR code, voir et retirer les appareils, suivre l'essai.
struct PhoneSettings: View {
    @ObservedObject private var phone = PhoneController.shared
    @AppStorage(PhoneController.enabledKey) private var enabled = false

    var body: some View {
        Form {
            Section {
                Toggle("Ouvrir Strapontin aux appareils du réseau local", isOn: Binding(get: { enabled }, set: { phone.setEnabled($0) }))
                if let problem = phone.problem {
                    Label(problem, systemImage: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                }
            } footer: {
                Text("Un téléphone, une tablette ou un autre ordinateur ouvre Strapontin dans son navigateur, sur le même Wi-Fi que ce Mac. Rien ne passe par Internet, et seul un appareil relié par le QR code est reconnu.")
                    .foregroundStyle(.secondary)
            }

            if phone.running {
                Section {
                    HStack(alignment: .top, spacing: 18) {
                        qrBlock(phone.qrNamed, caption: "Par le nom du Mac", address: phone.namedURL)
                        if phone.qrIP != nil, let ip = phone.ipURL {
                            qrBlock(phone.qrIP, caption: "Secours, par l'adresse IP", address: ip)
                        }
                    }
                    if let c = phone.code {
                        TimelineView(.periodic(from: .now, by: 1)) { ctx in
                            let left = max(0, Int(c.until.timeIntervalSince(ctx.date)))
                            VStack(alignment: .leading, spacing: 4) {
                                Text("Code : \(String(c.value.prefix(3))) \(String(c.value.dropFirst(3)))")
                                    .font(.system(.title2, design: .monospaced)).bold().textSelection(.enabled)
                                Text("Ce code ne sert qu'une fois et change dans \(left) s.").font(.callout).foregroundStyle(.secondary)
                            }
                        }
                    }
                } header: {
                    Text("Relier un appareil")
                } footer: {
                    Text("Vise le premier code avec l'appareil photo du téléphone ou de la tablette. S'il n'ouvre rien, prends le second : le nom du Mac ne marche pas sur ton réseau. Sur un ordinateur, ouvre l'adresse dans le navigateur et tape le code à 6 chiffres.")
                        .foregroundStyle(.secondary)
                }
            }

            Section("Appareils reliés") {
                if phone.phones.isEmpty {
                    Text("Aucun pour l'instant.").foregroundStyle(.secondary)
                }
                ForEach(phone.phones) { p in
                    HStack {
                        Image(systemName: p.name.contains("iPad") ? "ipad" : (p.name == "Mac" || p.name == "Ordinateur" ? "laptopcomputer" : "iphone"))
                        VStack(alignment: .leading) {
                            Text(p.name)
                            Text(seen(p)).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Retirer", role: .destructive) { phone.remove(p) }
                    }
                }
            }

            if !phone.reports.isEmpty {
                Section {
                    ForEach(phone.reports) { r in
                        HStack(alignment: .top, spacing: 8) {
                            Image(systemName: r.ok == false ? "xmark.circle.fill" : (r.ok == true ? "checkmark.circle.fill" : "circle"))
                                .foregroundStyle(r.ok == false ? .red : (r.ok == true ? .green : .secondary))
                            VStack(alignment: .leading, spacing: 2) {
                                Text(r.what).bold()
                                Text(r.detail).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
                                Text(context(r)).font(.caption2).foregroundStyle(.tertiary)
                            }
                        }
                    }
                    Button("Effacer") { phone.clearReports() }
                } header: {
                    Text("Ce que les appareils ont rapporté")
                } footer: {
                    Text("Aussi dans ~/Library/Logs/Strapontin/iphone.log.").foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
    }

    private func qrBlock(_ img: NSImage?, caption: String, address: String) -> some View {
        VStack(spacing: 6) {
            if let img {
                Image(nsImage: img).interpolation(.none).resizable().frame(width: 170, height: 170)
                    .padding(8).background(.white, in: RoundedRectangle(cornerRadius: 10))
            } else {
                RoundedRectangle(cornerRadius: 10).fill(.quaternary).frame(width: 186, height: 186)
                    .overlay(Text("QR code indisponible").font(.caption))
            }
            Text(caption).font(.caption).bold()
            Text(address).font(.caption2).foregroundStyle(.secondary).textSelection(.enabled)
        }
    }

    private func seen(_ p: PairedPhone) -> String {
        let f = RelativeDateTimeFormatter(); f.locale = Locale(identifier: "fr_FR")
        let rel = p.lastSeen.map { "vu " + f.localizedString(for: $0, relativeTo: Date()) } ?? "jamais vu"
        return "\(rel) · relié le \(p.pairedAt.formatted(date: .abbreviated, time: .omitted))"
    }

    private func context(_ r: PhoneReport) -> String {
        var parts = [r.date.formatted(date: .omitted, time: .standard)]
        if let s = r.standalone { parts.append(s ? "depuis l'icône" : "dans Safari") }
        parts.append(r.paired ? "appairé" : "non appairé")
        if let h = r.host { parts.append(h) }
        return parts.joined(separator: " · ")
    }
}
