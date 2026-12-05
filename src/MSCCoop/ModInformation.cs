using System;
using System.IO;
using System.Reflection;
using System.Resources;
using Harmony;
using MSCLoader;
using UnityEngine;
using UnityEngine.UI;

namespace MSCCoop;

// MSCLoader 1.4.2 exposes its full-information renderer only as an internal type.
// Reuse that renderer's controls for this mod; do not write its metadata or update cache.
static class ModInformation
{
    public const string GitHubUrl = "https://github.com/legaro-hub/SatsumaCoop";
    public const string DiscordUrl = "https://discord.gg/5XqygJ4RE6";
    public const string Summary = "Кооператив для My Summer Car: общий мир и совместная сборка Сатсумы. От одного до трёх игроков, Steam или IP / LAN.";

    const string StartText =
        "<b>Подключение</b>\n" +
        "Установите MSCLoader и одинаковые версии игры и мода. В главном меню откройте MULTIPLAYER, задайте ник и выберите внешний вид.\n\n" +
        "Хост создаёт лобби через Steam или IP / LAN. Гости принимают приглашение либо подключаются по IPv4. Все нажимают ГОТОВ, затем хост запускает игру. Хост может начать один.\n\n" +
        "<b>Общая кампания</b>\n" +
        "Мир сохраняет хост через штатное место сохранения. Чтобы вернуться к той же кампании, создайте лобби и выберите ПРОДОЛЖИТЬ. Имя кампании и прогресс сохраняются; кошельки раздельные.\n\n" +
        "Название кампании не создаёт отдельный слот. НОВОЕ ЛЕТО 1995 заменяет текущий мир. Перед игрой сделайте копию сохранения.\n\n" +
        "Вход в уже запущенный мир пока отсутствует. Для нового участника сохранитесь, вернитесь в главное меню и заново соберите лобби.\n\n" +
        "<b>Общение и помощь</b>\n" +
        "Микрофонного чата в моде нет — используйте Discord. В #баги можно сообщить об ошибке, в #игра-со-стримером — найти место на совместной трансляции. Играть своей компанией можно без заявки.";

    const string ProjectText =
        "<b>Тестовая версия.</b> Полная игровая проверка ещё не завершена. Возможны ошибки синхронизации, физики и отдельных заданий. Инструкция и известные проблемы опубликованы на GitHub.\n\n" +
        "Доработка: Dook'Aleys, адаптация с помощью ИИ. Тестеры кооператива: Dook'Aleys, Говяжья Голова, Дед Хасан.\n" +
        "Основа: MSC Co-op, Copyright © 2026 Kubilay Karaçar. Лицензия CC BY-NC-SA 4.0. Неофициальный мод для My Summer Car.";

    static bool attempted;
    static MethodInfo createHeader, createText, createButton, removeChildren;
    static FieldInfo headerContents, settingName, settingButton;
    static Sprite banner;

    public static void Install()
    {
        if (attempted) return;
        attempted = true;
        try
        {
            var type = typeof(Mod).Assembly.GetType("MSCLoader.ModMenuView", false);
            if (type == null) throw new MissingMemberException("MSCLoader.ModMenuView");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            var target = type.GetMethod("MetadataInfoList", flags, null, new[] { typeof(GameObject), typeof(Mod) }, null);
            createHeader = type.GetMethod("CreateHeader", flags, null, new[] { typeof(Transform), typeof(string), typeof(Color) }, null);
            createText = type.GetMethod("CreateText", flags, null, new[] { typeof(Transform), typeof(string) }, null);
            createButton = type.GetMethod("CreateButton", flags, null, new[] { typeof(Transform), typeof(string), typeof(Color), typeof(Color) }, null);
            removeChildren = type.GetMethod("RemoveChildren", flags, null, new[] { typeof(Transform) }, null);
            if (target == null || target.ReturnType != typeof(void) || createHeader == null || createText == null || createButton == null || removeChildren == null)
                throw new MissingMethodException("MSCLoader full-information renderer");
            headerContents = createHeader.ReturnType.GetField("HeaderListView", flags);
            settingName = createButton.ReturnType.GetField("settingName", flags);
            settingButton = createButton.ReturnType.GetField("button", flags);
            if (headerContents?.FieldType != typeof(GameObject) || settingName?.FieldType != typeof(Text) || settingButton?.FieldType != typeof(Button))
                throw new MissingFieldException("MSCLoader full-information controls");
            HarmonyInstance.Create("SatsumaCoop.ModInformation").Patch(target, null,
                new HarmonyMethod(typeof(ModInformation).GetMethod(nameof(Fill), BindingFlags.Static | BindingFlags.NonPublic)));
        }
        catch (Exception error)
        {
            ModConsole.Warning("Кооператив: полная информация недоступна в этой версии MSCLoader. Ссылки есть в описании. " + error.Message);
        }
    }

    static void Fill(object __instance, GameObject __0, Mod __1)
    {
        if (!(__1 is CoopMod) || __0 == null) return;
        GameObject staging = null;
        try
        {
            // Build off-screen first so an unsupported renderer keeps its original information.
            staging = new GameObject("SatsumaCoop.Info", typeof(RectTransform));
            staging.SetActive(false);
            var overview = Header(__instance, staging.transform, "САТСУМА: КООПЕРАТИВ  •  " + __1.Version);
            var image = new GameObject("Coop banner", typeof(RectTransform), typeof(LayoutElement), typeof(Image), typeof(CanvasGroup));
            image.transform.SetParent(overview, false);
            var layout = image.GetComponent<LayoutElement>();
            layout.preferredHeight = 220;
            layout.minHeight = 150;
            var graphic = image.GetComponent<Image>();
            graphic.sprite = Banner();
            graphic.preserveAspect = true;
            image.GetComponent<CanvasGroup>().blocksRaycasts = false;
            createText.Invoke(__instance, new object[] { overview, Summary });

            var links = Header(__instance, staging.transform, "МОД И СООБЩЕСТВО");
            Link(__instance, links, "DISCORD — СООБЩЕСТВО", DiscordUrl);
            Link(__instance, links, "GITHUB — МОД И ИНСТРУКЦИЯ", GitHubUrl);
            createText.Invoke(__instance, new object[] { Header(__instance, staging.transform, "КАК НАЧАТЬ"), StartText });
            createText.Invoke(__instance, new object[] { Header(__instance, staging.transform, "О ПРОЕКТЕ"), ProjectText });

            removeChildren.Invoke(__instance, new object[] { __0.transform });
            while (staging.transform.childCount > 0)
                staging.transform.GetChild(0).SetParent(__0.transform, false);
        }
        catch (Exception error)
        {
            ModConsole.Warning("Кооператив: не удалось оформить полную информацию. " + error.Message);
        }
        finally
        {
            if (staging != null) UnityEngine.Object.Destroy(staging);
        }
    }

    static Transform Header(object view, Transform parent, string title)
    {
        var group = createHeader.Invoke(view, new object[] { parent, title, new Color(.95f, .8f, .48f) });
        return ((GameObject)headerContents.GetValue(group)).transform;
    }

    static void Link(object view, Transform parent, string label, string url)
    {
        var element = createButton.Invoke(view, new object[] { parent, label, new Color(.97f, .9f, .74f), new Color(.16f, .19f, .18f) });
        var text = (Text)settingName.GetValue(element);
        text.alignment = TextAnchor.MiddleCenter;
        text.horizontalOverflow = HorizontalWrapMode.Wrap;
        var button = (Button)settingButton.GetValue(element);
        button.onClick.AddListener(() => Application.OpenURL(url));
    }

    static Sprite Banner()
    {
        if (banner != null) return banner;
        using (var stream = typeof(ModInformation).Assembly.GetManifestResourceStream("SatsumaCoop.InfoBanner"))
        {
            if (stream == null) throw new MissingManifestResourceException("SatsumaCoop.InfoBanner");
            using (var bytes = new MemoryStream())
            {
                var buffer = new byte[8192];
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) > 0) bytes.Write(buffer, 0, count);
                var texture = new Texture2D(2, 2, TextureFormat.RGB24, false) { name = "SatsumaCoop.InfoBanner", hideFlags = HideFlags.HideAndDontSave };
                if (!texture.LoadImage(bytes.ToArray()))
                {
                    UnityEngine.Object.Destroy(texture);
                    throw new FormatException("SatsumaCoop.InfoBanner PNG");
                }
                texture.Apply(false, true);
                banner = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f));
                banner.hideFlags = HideFlags.HideAndDontSave;
                return banner;
            }
        }
    }
}
