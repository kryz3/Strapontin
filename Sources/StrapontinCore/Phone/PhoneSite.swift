import Foundation

/// Ce qu'un iPhone a rapporté pendant l'essai (ouverture, vidéo comprise ou refusée, réponses aux questions).
public struct PhoneReport: Sendable, Identifiable {
    public let id = UUID()
    public var date: Date
    public var what: String
    public var detail: String
    /// L'iPhone a présenté un jeton d'appairage valable.
    public var paired: Bool
    /// Ouvert depuis l'icône de l'écran d'accueil (et non dans Safari).
    public var standalone: Bool?
    public var host: String?
    public var ok: Bool?
}

/// Les pages et l'API de l'app web, ouverte dans n'importe quel navigateur du réseau local : appairage, essai de lecture.
/// Tourne sur la file du serveur (pas le fil principal) : tout ce qu'elle touche est protégé.
public final class PhoneSite: @unchecked Sendable {
    public let pairing: PhonePairing
    /// Dossier des petites vidéos d'essai (Resources/phone-essai dans l'app).
    public let essaiMedia: URL?
    public let icon: Data?
    public let macName: String
    public var onReport: (@Sendable (PhoneReport) -> Void)?
    /// Appelé quand un iPhone vient d'être relié (pour rafraîchir la liste et changer le QR).
    public var onPaired: (@Sendable () -> Void)?
    /// Les pages de l'app web (Resources/webapp : index.html, app.js…). Sans elles, /app montre la page d'essai.
    public var webApp: URL?
    /// L'API de l'app (bibliothèque, lecture, télécommande), fournie par l'app Mac : appelée seulement pour un appareil
    /// relié. `nil` : chemin inconnu.
    public var api: (@Sendable (PhoneServer.Request) -> PhoneServer.Response?)?

    private let lock = NSLock()
    private var seenMedia: Set<String> = []

    public init(pairing: PhonePairing, essaiMedia: URL?, icon: Data?, macName: String) {
        self.pairing = pairing
        self.essaiMedia = essaiMedia
        self.icon = icon
        self.macName = macName
    }

    public func handle(_ req: PhoneServer.Request) -> PhoneServer.Response {
        let phone = pairing.phone(forToken: req.deviceToken)
        switch req.path {
        case "/pair":
            return pair(req)
        case "/", "/app":
            guard phone != nil else { return .html(Self.page(title: "Strapontin", body: Self.notPaired)) }
            if let index = webApp?.appendingPathComponent("index.html"), FileManager.default.fileExists(atPath: index.path) {
                return .file(index, mime: "text/html; charset=utf-8")
            }
            return .html(Self.page(title: "Strapontin", body: Self.app(macName: macName, essai: essaiMedia != nil)))
        case "/essai":
            return .html(Self.page(title: "Strapontin", body: phone == nil ? Self.notPaired : Self.app(macName: macName, essai: essaiMedia != nil)))
        case "/bienvenue":
            return .html(Self.page(title: "Strapontin", body: Self.welcome(macName: macName)))
        case "/manifest.webmanifest":
            return .data(status: 200, mime: "application/manifest+json", body: Data(Self.manifest.utf8))
        case "/icon.png", "/apple-touch-icon.png", "/apple-touch-icon-precomposed.png":
            guard let icon else { return .notFound }
            return .data(status: 200, mime: "image/png", body: icon, headers: ["Cache-Control": "max-age=86400"])
        case "/api/report":
            return report(req, paired: phone != nil)
        default:
            if req.path.hasPrefix("/essai/") { return essai(req, paired: phone != nil) }
            if req.path.hasPrefix("/app/") { return phone == nil ? .notFound : appFile(req.path) }
            guard phone != nil else {
                return .data(status: 401, mime: "application/json", body: Data(#"{"error":"Cet appareil n'est plus relié au Mac."}"#.utf8))
            }
            // Une commande (lecture, télécommande) doit venir de l'app elle-même : l'en-tête X-Strapontin oblige le
            // navigateur à demander la permission (refusée) si une autre page tente de l'envoyer.
            if req.path.hasPrefix("/api/"), Self.isCommand(req.path), req.header("x-strapontin") == nil {
                return .data(status: 403, mime: "application/json", body: Data(#"{"error":"Commande refusée."}"#.utf8))
            }
            return api?(req) ?? .notFound
        }
    }

    /// Les chemins d'API qui changent quelque chose (le reste ne fait que lire).
    static func isCommand(_ path: String) -> Bool {
        ["/api/play", "/api/mac", "/api/tv", "/api/progress", "/api/watched"].contains(path)
    }

    private func appFile(_ path: String) -> PhoneServer.Response {
        guard let dir = webApp else { return .notFound }
        let rel = String(path.dropFirst("/app/".count))
        guard !rel.isEmpty, !rel.contains(".."), !rel.hasPrefix("/") else { return .notFound }
        let url = dir.appendingPathComponent(rel)
        guard FileManager.default.fileExists(atPath: url.path) else { return .notFound }
        return .file(url, mime: Self.mime(rel))
    }

    private func pair(_ req: PhoneServer.Request) -> PhoneServer.Response {
        let code = req.query["c"] ?? ""
        let name = PhonePairing.deviceName(userAgent: req.header("user-agent"))
        switch pairing.redeem(code, name: name) {
        case .success(let token):
            emit(PhoneReport(date: Date(), what: "Appairage", detail: "\(name) relié par le QR code", paired: true, standalone: false,
                             host: req.header("host"), ok: true))
            onPaired?()
            return .redirect("/bienvenue", headers: ["Set-Cookie": PhonePairing.setCookieHeader(token: token)])
        case .failure(let f):
            emit(PhoneReport(date: Date(), what: "Appairage refusé", detail: f.message, paired: false, standalone: nil,
                             host: req.header("host"), ok: false))
            return .html(Self.page(title: "Code refusé", body: "<div class=\"lab\">Appairage</div><h1>Ce code ne marche pas</h1><p>\(Self.esc(f.message))</p>"), status: 403)
        }
    }

    /// Rapport envoyé par la page d'essai : GET /api/report?what=…&detail=…&standalone=1&ok=1
    private func report(_ req: PhoneServer.Request, paired: Bool) -> PhoneServer.Response {
        let q = req.query
        emit(PhoneReport(date: Date(), what: String((q["what"] ?? "?").prefix(80)), detail: String((q["detail"] ?? "").prefix(400)),
                         paired: paired, standalone: q["standalone"].map { $0 == "1" }, host: req.header("host"),
                         ok: q["ok"].map { $0 == "1" }))
        return .json("{\"paired\":\(paired)}")
    }

    private func essai(_ req: PhoneServer.Request, paired: Bool) -> PhoneServer.Response {
        guard let dir = essaiMedia else { return .notFound }
        let rel = String(req.path.dropFirst("/essai/".count))
        guard !rel.isEmpty, !rel.contains(".."), !rel.hasPrefix("/") else { return .notFound }
        let url = dir.appendingPathComponent(rel)
        guard FileManager.default.fileExists(atPath: url.path) else { return .notFound }
        // le lecteur vidéo de Safari envoie-t-il le cookie ? On le note une fois par vidéo et par cas.
        let key = "\(rel.split(separator: "/").first ?? "")|\(paired)"
        lock.lock(); let first = seenMedia.insert(key).inserted; lock.unlock()
        if first {
            emit(PhoneReport(date: Date(), what: "Requête vidéo", detail: "\(rel) : cookie \(paired ? "présent" : "absent")",
                             paired: paired, standalone: nil, host: req.header("host"), ok: paired))
        }
        return .file(url, mime: Self.mime(rel))
    }

    private func emit(_ r: PhoneReport) { onReport?(r) }

    static func mime(_ path: String) -> String {
        switch (path as NSString).pathExtension.lowercased() {
        case "m3u8": return "application/vnd.apple.mpegurl"
        case "m4s", "mp4": return "video/mp4"
        case "vtt": return "text/vtt; charset=utf-8"
        case "html": return "text/html; charset=utf-8"
        case "js": return "text/javascript; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "svg": return "image/svg+xml"
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "woff2": return "font/woff2"
        case "ttf": return "font/ttf"
        default: return "application/octet-stream"
        }
    }

    static func esc(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }

    // MARK: pages (style Loge : rouge rideau, laiton, titres en italique)

    static let manifest = """
    {"name":"Strapontin","short_name":"Strapontin","start_url":"/app","scope":"/","display":"standalone",\
    "background_color":"#0E0A0B","theme_color":"#0E0A0B","icons":[{"src":"/icon.png","sizes":"180x180","type":"image/png"}]}
    """

    static func page(title: String, body: String) -> String {
        """
        <!doctype html><html lang="fr"><head><meta charset="utf-8"><title>\(esc(title))</title>
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <link rel="manifest" href="/manifest.webmanifest"><link rel="apple-touch-icon" href="/icon.png">
        <meta name="apple-mobile-web-app-title" content="Strapontin"><meta name="theme-color" content="#0E0A0B">
        <style>
        body{margin:0 auto;max-width:760px;background:#0E0A0B;color:#EFE6D8;font:16px/1.5 -apple-system,system-ui,sans-serif;padding:max(20px,env(safe-area-inset-top)) 18px 40px}
        html{background:#0E0A0B}input.code{font:600 28px ui-monospace,monospace;letter-spacing:.3em;width:9ch;padding:10px 14px;border-radius:14px;border:1px solid #C9A24A;background:rgba(239,230,216,.08);color:#EFE6D8}
        h1{font:italic 400 30px/1.1 ui-serif,Georgia,serif;margin:10px 0 6px}h2{font:italic 400 22px ui-serif,Georgia,serif;margin:26px 0 8px}
        .lab{font-size:11px;letter-spacing:.14em;text-transform:uppercase;color:#C9A24A;font-weight:600}
        .card{background:rgba(239,230,216,.07);border:1px solid rgba(201,162,74,.38);border-radius:18px;padding:14px;margin:12px 0}
        .ok{color:#7FD99A}.ko{color:#FF8A9A}.dim{color:#BFB3A3;font-size:14px}
        a.btn,button{display:inline-block;background:#B3122E;color:#fff;border:1px solid #C9A24A;border-radius:999px;padding:11px 18px;font:600 15px system-ui;text-decoration:none;margin:4px 6px 4px 0}
        button.alt,a.alt{background:rgba(239,230,216,.12);border-color:rgba(201,162,74,.4)}
        video{width:100%;border-radius:12px;background:#000;margin-top:8px}code{color:#F2DFAE}
        </style></head><body>\(body)</body></html>
        """
    }

    static let notPaired = """
    <div class="lab">Strapontin</div><h1>Cet appareil n'est pas relié</h1>
    <p>Sur le Mac, ouvre Strapontin › Réglages › App web. Vise le QR code avec l'appareil photo, ou tape ici le code à 6 chiffres :</p>
    <form action="/pair" method="get"><input class="code" name="c" inputmode="numeric" autocomplete="one-time-code" maxlength="7" placeholder="000000" aria-label="Code à 6 chiffres"> <button type="submit">Relier</button></form>
    <p class="dim">Si tu viens d'ajouter l'icône sur l'écran d'accueil et que tu vois ce message, l'appairage ne l'a pas suivie : dis-le, c'est justement ce que l'essai vérifie.</p>
    <script>fetch('/api/report?what='+encodeURIComponent('Page sans appairage')+'&standalone='+((navigator.standalone||matchMedia('(display-mode: standalone)').matches)?1:0)+'&ok=0')</script>
    """

    static func welcome(macName: String) -> String {
        """
        <div class="lab">Appairage réussi</div><h1>Votre place est gardée</h1>
        <p>Cet appareil est relié au Strapontin de <b>\(esc(macName))</b>.</p>
        <div class="card"><div class="lab">Dernière étape : installer l'app web</div>
        <ul><li><b>iPhone, iPad</b> : Partager, puis « Sur l'écran d'accueil ».</li>
        <li><b>Android</b> : menu ⋮ du navigateur, puis « Installer l'application » ou « Ajouter à l'écran d'accueil ».</li>
        <li><b>Ordinateur</b> : icône d'installation dans la barre d'adresse (Chrome, Edge), ou Fichier › Ajouter au Dock (Safari sur Mac).</li></ul>
        <p>Ouvre ensuite l'icône <b>Strapontin</b> : l'appairage doit suivre, sans rien retaper.</p></div>
        <p class="dim">Si l'option d'installation n'apparaît pas, c'est un résultat aussi : dis-le.</p>
        <a class="btn alt" href="/app">Faire l'essai dans Safari d'abord</a>
        <script>try{localStorage.setItem('sp_ls',new Date().toISOString())}catch(e){}</script>
        """
    }

    static func app(macName: String, essai: Bool) -> String {
        let videos = essai ? """
        <h2>1 · HEVC, son AAC</h2><p class="dim">Le format que le Mac fabriquera pour un MKV en HEVC.</p>
        <video id="v1" playsinline controls preload="metadata" src="/essai/hevc/media.m3u8"></video><div id="s1" class="dim">en attente</div>
        <h2>2 · H.264, son AC3 5.1, sous-titres</h2><p class="dim">Lance-la : un sous-titre en français doit apparaître à 1 s.</p>
        <video id="v2" playsinline controls preload="metadata" src="/essai/h264ac3/master.m3u8"></video><div id="s2" class="dim">en attente</div>
        <h2>3 · MP4 servi tel quel</h2>
        <video id="v3" playsinline controls preload="metadata" src="/essai/direct.mp4"></video><div id="s3" class="dim">en attente</div>
        <h2>Écran verrouillé</h2><p class="dim">Sur un téléphone : lance une vidéo, verrouille l'écran 10 secondes, puis reviens. Le son a-t-il continué ?</p>
        <button onclick="say(this,'Son écran verrouillé','continue',1)">Oui, il a continué</button><button class="alt" onclick="say(this,'Son écran verrouillé','coupé',0)">Non, coupé</button>
        <h2>Sous-titres de la vidéo 2</h2>
        <button onclick="say(this,'Sous-titres','visibles',1)">Je les vois</button><button class="alt" onclick="say(this,'Sous-titres','absents',0)">Rien</button>
        """ : "<p class=\"ko\">Les vidéos d'essai manquent dans cette build.</p>"
        return """
        <div class="lab" id="mode">…</div><h1>Strapontin · essai</h1>
        <div class="card" id="env">Je vérifie…</div>
        \(videos)
        <p class="dim" style="margin-top:20px">Tout part sur le Mac, dans Réglages › App web. Rien à recopier.</p>
        <script>
        const sa=!!navigator.standalone||matchMedia('(display-mode: standalone)').matches;
        document.getElementById('mode').textContent=sa?"Ouvert depuis l'écran d'accueil":"Ouvert dans Safari";
        function rep(what,detail,ok){return fetch('/api/report?what='+encodeURIComponent(what)+'&detail='+encodeURIComponent(detail||'')+'&standalone='+(sa?1:0)+(ok===undefined?'':'&ok='+ok)).then(r=>r.json()).catch(e=>({}))}
        function say(b,what,answer,ok){rep(what,answer,ok);b.textContent+=' ✓'}
        let ls=null;try{ls=localStorage.getItem('sp_ls')}catch(e){}
        rep('Ouverture',(sa?'icône':'Safari')+' · '+location.host+' · localStorage '+(ls?'présent':'absent')+' · sécurisé '+(window.isSecureContext?'oui':'non')).then(j=>{
          document.getElementById('env').innerHTML=(j.paired?'<div class="ok">✓ Appairage reconnu</div>':'<div class="ko">✗ Appairage perdu</div>')+
          '<div>Adresse : <code>'+location.host+'</code></div><div class="dim">Données de la page : '+(ls?'présentes':'absentes')+' · connexion sécurisée : '+(window.isSecureContext?'oui':'non')+'</div>'});
        for(const [id,label] of [['v1','HEVC + AAC'],['v2','H.264 + AC3 5.1 + VTT'],['v3','MP4 direct']]){
          const v=document.getElementById(id);if(!v)continue;const s=document.getElementById('s'+id.slice(1));const sent={};
          const once=(k,d,ok)=>{if(sent[k])return;sent[k]=1;rep('Vidéo '+label,k+(d?' · '+d:''),ok)};
          v.addEventListener('loadedmetadata',()=>{s.innerHTML='<span class="ok">✓ comprise : '+v.videoWidth+'×'+v.videoHeight+'</span>';once('comprise',v.videoWidth+'×'+v.videoHeight+', pistes texte '+(v.textTracks?v.textTracks.length:'?'),1)});
          v.addEventListener('playing',()=>{s.innerHTML+=' · <span class="ok">lecture</span>';once('lecture','',1)});
          v.addEventListener('error',()=>{const c=v.error?v.error.code:0;s.innerHTML='<span class="ko">✗ refusée (code '+c+')</span>';once('refusée','code '+c,0)});
        }
        </script>
        """
    }
}
