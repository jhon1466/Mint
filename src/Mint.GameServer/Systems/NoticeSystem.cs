using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// What every player must know: Mint is free, nobody may sell it, who made it and where it is (F-268).
/// One mail that is always in the mailbox and cannot be deleted, and the text beside the UID of the main screen.
/// </summary>
internal static class NoticeSystem
{
    public const string MailId = "Mint_FreeNotice", Author = "jhon1466", Repository = "https://github.com/jhon1466/Mint";
    /// <summary>Client_SyncServerVersionName: the client keeps the text and draws it every time that screen opens.</summary>
    public const int VersionNameFn = 191;
    public const string Label = "Mint · 免费 FREE GRATIS · github.com/jhon1466/Mint";
    const long Day = 86400;

    /// <summary>The languages of the official mails; each client shows its own.</summary>
    internal static readonly (string Language, string Title, string Content, string Link)[] Texts =
    [
        ("zh-Hans", "Mint 完全免费 · 禁止出售", "Mint 是免费的非商业私人服务器，任何人不得出售本服务器或其访问权限。\n\n如果你是花钱买来的，你被骗了：请立即申请退款并举报卖家。\n\n作者：jhon1466\n唯一官方下载地址：\n" + Repository + "\n\n祝你游戏愉快！", "Mint 官方仓库 (GitHub)"),
        ("zh-Hant", "Mint 完全免費 · 禁止出售", "Mint 是免費的非商業私人伺服器，任何人不得出售本伺服器或其存取權限。\n\n如果你是花錢買來的，你被騙了：請立即申請退款並檢舉賣家。\n\n作者：jhon1466\n唯一官方下載位址：\n" + Repository + "\n\n祝你遊戲愉快！", "Mint 官方儲存庫 (GitHub)"),
        ("en", "Mint is FREE · Not for sale", "Mint is a free, non-commercial private server. Nobody is allowed to sell it or to sell access to it.\n\nIf you paid for it, you were scammed: ask for a refund and report the seller.\n\nCreated by jhon1466\nOnly official download:\n" + Repository + "\n\nEnjoy the game!", "Official Mint repository (GitHub)"),
        ("ja", "Mint は無料です · 販売禁止", "Mint は無料・非営利のプライベートサーバーです。本体やアクセス権の販売は誰にも認められていません。\n\nお金を払って入手した場合は詐欺です。返金を求め、販売者を通報してください。\n\n作者：jhon1466\n唯一の公式配布元：\n" + Repository + "\n\nゲームをお楽しみください！", "Mint 公式リポジトリ (GitHub)"),
        ("ko", "Mint는 무료입니다 · 판매 금지", "Mint는 무료 비영리 개인 서버입니다. 누구도 서버나 접속 권한을 판매할 수 없습니다.\n\n돈을 내고 구했다면 사기를 당한 것입니다. 환불을 요청하고 판매자를 신고하세요.\n\n제작자: jhon1466\n유일한 공식 다운로드:\n" + Repository + "\n\n즐거운 게임 되세요!", "Mint 공식 저장소 (GitHub)"),
        ("es", "Mint es GRATIS · No se vende", "Mint es un servidor privado gratuito y no comercial. Nadie puede venderlo ni vender el acceso.\n\nSi pagaste por él, te estafaron: pide el reembolso y denuncia al vendedor.\n\nCreado por jhon1466\nÚnica descarga oficial:\n" + Repository + "\n\n¡Que lo disfrutes!", "Repositorio oficial de Mint (GitHub)"),
        ("de", "Mint ist KOSTENLOS · Nicht verkäuflich", "Mint ist ein kostenloser, nicht kommerzieller privater Server. Niemand darf ihn oder den Zugang dazu verkaufen.\n\nWenn du dafür bezahlt hast, wurdest du betrogen: Fordere dein Geld zurück und melde den Verkäufer.\n\nErstellt von jhon1466\nEinziger offizieller Download:\n" + Repository + "\n\nViel Spaß beim Spielen!", "Offizielles Mint-Repository (GitHub)"),
        ("fr", "Mint est GRATUIT · Vente interdite", "Mint est un serveur privé gratuit et non commercial. Personne n’a le droit de le vendre ni d’en vendre l’accès.\n\nSi vous l’avez payé, vous avez été victime d’une arnaque : demandez un remboursement et signalez le vendeur.\n\nCréé par jhon1466\nSeul téléchargement officiel :\n" + Repository + "\n\nBon jeu !", "Dépôt officiel de Mint (GitHub)"),
        ("ru", "Mint — БЕСПЛАТНО · Не для продажи", "Mint — бесплатный некоммерческий частный сервер. Никто не имеет права продавать его или доступ к нему.\n\nЕсли вы за него заплатили, вас обманули: потребуйте возврат денег и пожалуйтесь на продавца.\n\nАвтор: jhon1466\nЕдинственная официальная загрузка:\n" + Repository + "\n\nПриятной игры!", "Официальный репозиторий Mint (GitHub)"),
    ];

    /// <summary>"zh-CN" goes first, as in the official mails, with the simplified text.</summary>
    static string All(Func<(string Language, string Title, string Content, string Link), string> text) =>
        $"<zh-CN>{text(Texts[0])}</>" + string.Concat(Texts.Select(t => $"<{t.Language}>{text(t)}</>"));

    public static StateRpc Beside() => new(VersionNameFn, w => w.Text(Label));

    /// <summary>Row of MailRecord: always there, starred and permanent, dated today so that it never expires.</summary>
    public static RecordValue[] Row(bool read, DateTimeOffset now)
    {
        long today = now.ToUnixTimeSeconds() / Day * Day;
        return
        [
            RecordValue.Wide(MailId), 0, 0, RecordValue.Wide(All(t => t.Title)), RecordValue.Wide(""), RecordValue.Wide(All(t => t.Content)), RecordValue.Wide(""),
            RecordValue.Wide($"Mint · {Author}"), RecordValue.Wide(""), RecordValue.Wide(""), RecordValue.Long(today), RecordValue.Long(today + 180 * Day), 0, 1,
            read ? 1 : 0, 1, 2, 1, RecordValue.Wide($"{Repository}|{All(t => t.Link)}")
        ];
    }
}
