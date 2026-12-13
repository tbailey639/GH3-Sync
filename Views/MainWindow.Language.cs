using System.Windows;
using System.Windows.Controls;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    // es, pt-BR, fr, de, it, ja, ko. Keep the source label for switching back.
    private static readonly Dictionary<string, string[]> Captions = new()
    {
        ["Home"] = ["Inicio", "Início", "Accueil", "Start", "Home", "ホーム", "홈"],
        ["LIBRARY"] = ["BIBLIOTECA", "BIBLIOTECA", "BIBLIOTHÈQUE", "BIBLIOTHEK", "LIBRERIA", "ライブラリ", "라이브러리"],
        ["MULTIPLAYER"] = ["MULTIJUGADOR", "MULTIJOGADOR", "MULTIJOUEUR", "MEHRSPIELER", "MULTIGIOCATORE", "マルチプレイ", "멀티플레이"],
        ["SYSTEM"] = ["SISTEMA", "SISTEMA", "SYSTÈME", "SYSTEM", "SISTEMA", "システム", "시스템"],
        ["Account & Profile"] = ["Cuenta y perfil", "Conta e perfil", "Compte et profil", "Konto und Profil", "Account e profilo", "アカウントとプロフィール", "계정 및 프로필"],
        ["Welcome"] = ["Hola", "Olá", "Bienvenue", "Willkommen", "Ciao", "ようこそ", "환영합니다"],
        ["Welcome back"] = ["Bienvenido", "Boas-vindas", "Bon retour", "Willkommen zurück", "Bentornato", "おかえりなさい", "다시 오신 걸 환영합니다"],
        ["Import songs"] = ["Importar canciones", "Importar músicas", "Importer", "Importieren", "Importa brani", "曲をインポート", "곡 가져오기"],
        ["Create a song"] = ["Crear canción", "Criar música", "Créer un titre", "Song erstellen", "Crea brano", "曲を作成", "곡 만들기"],
        ["Play online"] = ["Jugar en línea", "Jogar online", "Jouer en ligne", "Online spielen", "Gioca online", "オンラインプレイ", "온라인 플레이"],
        ["Save history"] = ["Guardados", "Histórico", "Sauvegardes", "Spielstände", "Salvataggi", "セーブ履歴", "저장 기록"],
        ["Refresh"] = ["Actualizar", "Atualizar", "Actualiser", "Aktualisieren", "Aggiorna", "更新", "새로 고침"],
        ["Fullscreen"] = ["Pantalla completa", "Tela cheia", "Plein écran", "Vollbild", "Schermo intero", "全画面", "전체 화면"],
        ["TODAY’S PRACTICE"] = ["PRÁCTICA DE HOY", "TREINO DE HOJE", "ENTRAÎNEMENT DU JOUR", "HEUTIGES TRAINING", "ESERCIZIO DI OGGI", "今日の練習", "오늘의 연습"],
        ["YOUR WEEK"] = ["TU SEMANA", "SUA SEMANA", "VOTRE SEMAINE", "DEINE WOCHE", "LA TUA SETTIMANA", "今週の記録", "이번 주"],
        ["Test a song"] = ["Probar canción", "Testar música", "Tester un titre", "Song testen", "Prova brano", "曲をテスト", "곡 테스트"],
        ["Change goal"] = ["Cambiar meta", "Alterar meta", "Changer le but", "Ziel ändern", "Cambia obiettivo", "目標を変更", "목표 변경"],
        ["On rotation"] = ["En rotación", "Em rotação", "En rotation", "Im Wechsel", "In rotazione", "ローテーション", "추천 곡"],
        ["Favorites"] = ["Favoritos", "Favoritos", "Favoris", "Favoriten", "Preferiti", "お気に入り", "즐겨찾기"],
        ["Recently updated"] = ["Actualizadas", "Atualizadas", "Mises à jour", "Aktualisiert", "Aggiornati", "最近更新した曲", "최근 업데이트"],
        ["Recently played"] = ["Jugadas", "Tocadas", "Joués récemment", "Zuletzt gespielt", "Suonati", "最近プレイした曲", "최근 플레이"],
        ["Your tour"] = ["Tu gira", "Sua turnê", "Votre tournée", "Deine Tour", "Il tuo tour", "ツアー記録", "내 투어"],
        ["Downloads"] = ["Descargas", "Downloads", "Téléchargements", "Downloads", "Download", "ダウンロード", "다운로드"],
        ["Play snippets on hover"] = ["Escuchar al pasar el cursor", "Ouvir ao passar o mouse", "Écouter au survol", "Beim Zeigen anhören", "Ascolta al passaggio", "カーソルを合わせて試聴", "마우스를 올려 미리 듣기"],
        ["Find missing covers online"] = ["Buscar portadas en línea", "Buscar capas online", "Chercher les pochettes en ligne", "Fehlende Cover online suchen", "Cerca copertine online", "不足したジャケットをオンライン検索", "누락된 표지 온라인 검색"],
        ["Settings"] = ["Ajustes", "Configurações", "Paramètres", "Einstellungen", "Impostazioni", "設定", "설정"],
        ["General & Paths"] = ["General y rutas", "Geral e caminhos", "Général et chemins", "Allgemein und Pfade", "Generale e percorsi", "一般とパス", "일반 및 경로"],
        ["Appearance & Overlay"] = ["Aspecto y panel", "Aparência e painel", "Affichage et interface", "Darstellung", "Aspetto e overlay", "外観とオーバーレイ", "모양 및 오버레이"],
        ["Security & Privacy"] = ["Seguridad y privacidad", "Segurança e privacidade", "Sécurité et confidentialité", "Sicherheit und Datenschutz", "Sicurezza e privacy", "セキュリティとプライバシー", "보안 및 개인정보"],
        ["Updates & Compatibility"] = ["Actualizaciones", "Atualizações", "Mises à jour", "Updates", "Aggiornamenti", "更新と互換性", "업데이트 및 호환성"],
        ["How-To Guide"] = ["Guía", "Guia", "Guide", "Anleitung", "Guida", "使い方", "사용법"],
        ["Credits"] = ["Créditos", "Créditos", "Crédits", "Mitwirkende", "Crediti", "クレジット", "크레딧"],
        ["Logs"] = ["Registros", "Registros", "Journaux", "Protokolle", "Registri", "ログ", "로그"],
        ["Open Home on startup"] = ["Abrir Inicio al arrancar", "Abrir Início ao iniciar", "Afficher l’accueil au démarrage", "Startseite beim Start öffnen", "Apri Home all’avvio", "起動時にホームを開く", "시작 시 홈 열기"],
        ["Large controls"] = ["Controles grandes", "Controles grandes", "Grandes commandes", "Große Bedienelemente", "Controlli grandi", "大きい操作ボタン", "큰 버튼"],
        ["Controller navigation"] = ["Navegar con mando", "Usar controle", "Navigation à la manette", "Controllersteuerung", "Usa controller", "コントローラー操作", "컨트롤러 탐색"],
        ["Reduce motion"] = ["Reducir movimiento", "Reduzir movimento", "Réduire les animations", "Bewegung reduzieren", "Riduci movimento", "動きを減らす", "동작 줄이기"],
        ["Save Settings"] = ["Guardar ajustes", "Salvar configurações", "Enregistrer", "Speichern", "Salva impostazioni", "設定を保存", "설정 저장"],
        ["Browse..."] = ["Examinar...", "Procurar...", "Parcourir...", "Durchsuchen...", "Sfoglia...", "参照...", "찾아보기..."],
        ["Guitar Hero III Installation Directory"] = ["Carpeta de Guitar Hero III", "Pasta do Guitar Hero III", "Dossier Guitar Hero III", "Guitar Hero III-Ordner", "Cartella Guitar Hero III", "Guitar Hero III インストール先", "Guitar Hero III 설치 폴더"],
        ["Custom Songs Project Directory"] = ["Carpeta de proyectos", "Pasta de projetos", "Dossier des projets", "Projektordner", "Cartella progetti", "カスタム曲の保存先", "사용자 곡 프로젝트 폴더"],
        ["Behavior & P2P Privacy"] = ["Comportamiento y privacidad P2P", "Comportamento e privacidade P2P", "Comportement et confidentialité P2P", "Verhalten und P2P-Datenschutz", "Comportamento e privacy P2P", "動作とP2Pプライバシー", "동작 및 P2P 개인정보"],
        ["Language & Internationalization (8 Supported Languages)"] = ["Idioma", "Idioma", "Langue", "Sprache", "Lingua", "言語", "언어"],
        ["Performance & Hardware Engine (Windows 11 Boost)"] = ["Rendimiento y hardware", "Desempenho e hardware", "Performances et matériel", "Leistung und Hardware", "Prestazioni e hardware", "パフォーマンスとハードウェア", "성능 및 하드웨어"],
        ["Install imported and synced songs directly into Guitar Hero III"] = ["Instalar directamente las canciones importadas y sincronizadas", "Instalar músicas importadas e sincronizadas diretamente", "Installer directement les titres importés et synchronisés", "Importierte und synchronisierte Songs direkt installieren", "Installa direttamente i brani importati e sincronizzati", "インポート・同期した曲をゲームに直接インストール", "가져온 곡과 동기화한 곡 바로 설치"],
        ["Minimize GH3-Sync to system tray when launching GH3.exe"] = ["Minimizar al iniciar GH3", "Minimizar ao iniciar GH3", "Réduire au lancement de GH3", "Beim GH3-Start minimieren", "Riduci all’avvio di GH3", "GH3起動時にトレイに最小化", "GH3 시작 시 트레이로 최소화"],
        ["Enable Windows 11 High-Precision Timer Boost (0.5ms microsecond note timing)"] = ["Temporizador de alta precisión de Windows 11", "Temporizador de alta precisão do Windows 11", "Minuteur haute précision Windows 11", "Windows 11-Hochpräzisionstimer", "Timer ad alta precisione Windows 11", "Windows 11 高精度タイマーを有効化", "Windows 11 고정밀 타이머 사용"],
        ["Friends"] = ["Amigos", "Amigos", "Amis", "Freunde", "Amici", "フレンド", "친구"],
        ["Career Saves"] = ["Partidas", "Carreiras", "Sauvegardes", "Spielstände", "Salvataggi", "キャリアセーブ", "커리어 저장"],
        ["Import & Convert Songs"] = ["Importar y convertir", "Importar e converter", "Importer et convertir", "Importieren und konvertieren", "Importa e converti", "曲のインポートと変換", "곡 가져오기 및 변환"],
        ["P2P Sync & Lobby Setlist"] = ["Sincronización y repertorio", "Sincronização e repertório", "Synchronisation et répertoire", "Synchronisierung und Setliste", "Sincronizzazione e scaletta", "P2P同期とセットリスト", "P2P 동기화 및 세트리스트"],
        ["Tools & Stem Separation"] = ["Herramientas y separación", "Ferramentas e separação", "Outils et séparation", "Werkzeuge und Spurtrennung", "Strumenti e separazione", "ツールと音源分離", "도구 및 음원 분리"],
        ["Search"] = ["Buscar", "Pesquisar", "Rechercher", "Suchen", "Cerca", "検索", "검색"],
        ["Clear"] = ["Limpiar", "Limpar", "Effacer", "Leeren", "Cancella", "クリア", "지우기"],
        ["Close"] = ["Cerrar", "Fechar", "Fermer", "Schließen", "Chiudi", "閉じる", "닫기"],
        ["Notifications"] = ["Avisos", "Notificações", "Notifications", "Benachrichtigungen", "Notifiche", "通知", "알림"],
        ["My profile"] = ["Mi perfil", "Meu perfil", "Mon profil", "Mein Profil", "Il mio profilo", "プロフィール", "내 프로필"],
        ["Achievements"] = ["Logros", "Conquistas", "Succès", "Erfolge", "Obiettivi", "実績", "업적"],
        ["Minimize to system tray (keep P2P active when minimized or closing window)"] = ["Minimizar a la bandeja y mantener P2P al cerrar", "Minimizar para a bandeja com P2P ativo ao fechar", "Réduire dans la zone de notification et conserver le P2P à la fermeture", "Beim Schließen minimieren und P2P aktiv lassen", "Riduci a icona e mantieni P2P alla chiusura", "閉じてもトレイに最小化してP2Pを継続", "닫아도 트레이에서 P2P 유지"],
        ["Online P2P Sharing Enabled (uncheck for Offline Mode — blocks external peers & closes UPnP port 7373)"] = ["Compartir por P2P (desmarca para desconectar)", "Compartilhamento P2P (desmarque para ficar offline)", "Partage P2P (décocher pour passer hors ligne)", "P2P-Freigabe (für Offlinebetrieb deaktivieren)", "Condivisione P2P (deseleziona per modalità offline)", "P2P共有（オフにすると外部接続を遮断しUPnPポート7373を閉じます）", "P2P 공유 사용 (해제 시 오프라인)"],
        ["Enable Built-In Cloudflare Worker Relay fallback when direct P2P / UPnP is blocked by CGNAT"] = ["Usar Cloudflare si falla P2P directo", "Usar Cloudflare se P2P direto falhar", "Utiliser Cloudflare si le P2P direct échoue", "Bei blockiertem P2P Cloudflare nutzen", "Usa Cloudflare se P2P è bloccato", "直接接続できない場合にCloudflare中継を使用", "직접 연결 불가 시 Cloudflare 릴레이 사용"],
        ["Enable Discord Rich Presence (show live Guitar Hero III / GH3-Sync status on Discord)"] = ["Mostrar actividad en Discord", "Mostrar atividade no Discord", "Afficher l’activité sur Discord", "Aktivität auf Discord anzeigen", "Mostra attività su Discord", "Discordにプレイ状況を表示", "Discord에 활동 표시"],
        ["Auto-Normalize created song volume via two-pass linear mastering (-13.5 LUFS @ 48 kHz)"] = ["Normalizar volumen automáticamente (-13.5 LUFS)", "Normalizar volume automaticamente (-13.5 LUFS)", "Normaliser le volume automatiquement (-13,5 LUFS)", "Lautstärke automatisch normalisieren (-13,5 LUFS)", "Normalizza volume automaticamente (-13,5 LUFS)", "作成した曲の音量を自動調整 (-13.5 LUFS)", "곡 음량 자동 정규화 (-13.5 LUFS)"],
        ["Active Zero-Trust Sonic Quarantine (Pre-scan archives against zip bombs & exploits)"] = ["Analizar archivos antes de extraer", "Verificar arquivos antes de extrair", "Analyser les archives avant extraction", "Archive vor dem Entpacken prüfen", "Controlla gli archivi prima di estrarli", "展開前にアーカイブをスキャン", "압축 해제 전 검사"],
        ["Use CUDA for Demucs when available"] = ["Usar CUDA para Demucs si está disponible", "Usar CUDA no Demucs quando disponível", "Utiliser CUDA pour Demucs si disponible", "CUDA für Demucs verwenden, falls verfügbar", "Usa CUDA per Demucs se disponibile", "利用可能な場合はDemucsでCUDAを使用", "가능하면 Demucs에 CUDA 사용"],
    };

    private static string Caption(string key)
    {
        int index = LocalizationService.CurrentLanguage switch
        {
            "es" => 0, "pt-BR" => 1, "fr" => 2, "de" => 3, "it" => 4, "ja" => 5, "ko" => 6, _ => -1
        };
        return index >= 0 && Captions.TryGetValue(key, out var row) ? row[index] : key;
    }

    private readonly List<Action> _captionUpdates = new();

    // Capture only static XAML before library and profile data are populated.
    private void CaptureCaptions(DependencyObject node)
    {
        if (node is TextBlock block && block.Inlines.Count <= 1)
            Register(block.Text, value => block.Text = value);
        else if (node is ButtonBase button && button.Content is string content)
            Register(content, value => button.Content = value);
        else if (node is HeaderedContentControl panel && panel.Header is string header)
            Register(header, value => panel.Header = value);

        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject element) CaptureCaptions(element);

        void Register(string label, Action<string> set)
        {
            int start = 0;
            while (start < label.Length && !char.IsLetterOrDigit(label[start])) start++;
            string key = label[start..].Replace(" • F11", "");
            if (Captions.ContainsKey(key))
                _captionUpdates.Add(() => set(label.Replace(key, Caption(key))));
        }
    }
}
