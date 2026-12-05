using System;
using System.Collections.Generic;
namespace MSCCoop;

static class RecoveryNames
{
    static readonly Dictionary<string,string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        {"ax","Топор"}, {"log","Чурка"}, {"firewood","Полено"}, {"wood carrier","Переноска для дров"},
        {"beer case","Ящик пива"}, {"beer bottle","Пивная бутылка"}, {"bottle","Бутылка"}, {"kilju","Брага"},
        {"bucket","Ведро для браги"}, {"bucket lid","Крышка ведра"}, {"water bucket","Ведро с водой"}, {"dipper","Ковш"},
        {"coffee cup","Кружка"}, {"coffee pan","Кофейник"}, {"camera","Фотоаппарат"}, {"flashlight","Фонарик"},
        {"car jack","Домкрат"}, {"floor jack","Подкатной домкрат"}, {"motor hoist","Подъёмник двигателя"}, {"spanner set","Набор ключей"},
        {"sledgehammer","Кувалда"}, {"digging bar","Лом"}, {"fish trap","Ловушка для рыбы"}, {"garbage barrel","Бочка"},
        {"gasoline","Канистра бензина"}, {"diesel","Канистра дизеля"}, {"grill","Гриль"}, {"sofa","Диван"},
        {"milk","Молоко"}, {"sausages","Сосиски"}, {"pizza","Пицца"}, {"macaron box","Макароны"},
        {"basketball","Баскетбольный мяч"}, {"tv remote control","Пульт телевизора"}, {"notepad","Блокнот"}, {"diskette","Дискета"},
        {"fireworks bag","Фейерверки"}, {"wiring mess","Проводка"}, {"well cover","Крышка колодца"},
        {"airfilter","Воздушный фильтр"}, {"alternator","Генератор"}, {"battery","Аккумулятор"},
        {"back panel","Задняя полка"}, {"bootlid","Крышка багажника"}, {"hood","Капот"},
        {"bumper front","Передний бампер"}, {"bumper rear","Задний бампер"}, {"grille","Решётка радиатора"}, {"grille gt","Решётка GT"},
        {"door left","Левая дверь"}, {"door right","Правая дверь"}, {"fender left","Левое крыло"}, {"fender right","Правое крыло"},
        {"headlight left","Левая фара"}, {"headlight right","Правая фара"}, {"rear light left","Левый задний фонарь"}, {"rear light right","Правый задний фонарь"},
        {"block","Блок двигателя"}, {"crankshaft","Коленвал"}, {"crankshaft pulley","Шкив коленвала"},
        {"camshaft","Распредвал"}, {"camshaft gear","Шестерня распредвала"}, {"cylinder head","Головка блока"}, {"head gasket","Прокладка ГБЦ"},
        {"carburator","Карбюратор"}, {"distributor","Трамблёр"}, {"starter","Стартер"}, {"electrics","Электрика"},
        {"engine plate","Пластина двигателя"}, {"flywheel","Маховик"}, {"gearbox","Коробка передач"}, {"drive gear","Привод коробки"},
        {"clutch cover plate","Кожух сцепления"}, {"clutch disc","Диск сцепления"}, {"clutch pressure plate","Корзина сцепления"},
        {"clutch lining","Жидкость сцепления"}, {"clutch master cylinder","Главный цилиндр сцепления"},
        {"brake lining","Тормозная жидкость"}, {"brake master cylinder","Главный тормозной цилиндр"},
        {"disc brake","Дисковый тормоз"}, {"drum brake","Барабанный тормоз"}, {"handbrake","Ручной тормоз"},
        {"fuel pump","Бензонасос"}, {"fuel strainer","Топливный фильтр"}, {"fuel tank","Бензобак"}, {"fuel tank pipe","Горловина бензобака"},
        {"exhaust pipe","Выхлопная труба"}, {"exhaust muffler","Глушитель"}, {"headers","Выпускной коллектор"},
        {"oil filter","Масляный фильтр"}, {"oilpan","Масляный поддон"}, {"rocker shaft","Ось коромысел"},
        {"rocker cover","Клапанная крышка"}, {"rocker cover gt","Клапанная крышка GT"}, {"timing chain","Цепь ГРМ"}, {"timing cover","Крышка ГРМ"},
        {"water pump","Водяной насос"}, {"water pump pulley","Шкив водяного насоса"}, {"radiator","Радиатор"},
        {"dashboard","Приборная панель"}, {"dashboard meters","Приборы"}, {"clock gauge","Часы"}, {"rpm gauge","Тахометр"},
        {"radio","Радио"}, {"center console gt","Центральная консоль GT"}, {"subwoofer panel","Полка сабвуферов"},
        {"fur dices","Плюшевые кубики"}, {"radar buster","Антирадар"}, {"xmas lights","Гирлянда"},
        {"seat driver","Водительское сиденье"}, {"seat passenger","Пассажирское сиденье"}, {"seat rear","Заднее сиденье"},
        {"gear stick","Рычаг передач"}, {"gear linkage","Тяга переключения передач"}, {"halfshaft","Полуось"},
        {"steering column","Рулевая колонка"}, {"steering rack","Рулевая рейка"}, {"stock steering wheel","Штатный руль"}, {"gt steering wheel","Руль GT"},
        {"coil spring","Пружина"}, {"long coil spring","Длинная пружина"}, {"shock absorber","Амортизатор"}, {"sub frame","Подрамник"},
        {"wheel regula","Колесо"}, {"goal1","Ворота 1"}, {"goal2","Ворота 2"}
    };
    static readonly string[][] Sides = { new[]{"fl","передний левый"}, new[]{"fr","передний правый"}, new[]{"rl","задний левый"}, new[]{"rr","задний правый"} };
    public static string Display(string native)
    {
        string name=(native ?? "Предмет").Replace("(Clone)","").Replace("(itemx)","").Replace("(xxxxx)","").Replace('_',' ').Trim();
        if(Names.TryGetValue(name,out var label)) return label;
        if(name.StartsWith("piston",StringComparison.OrdinalIgnoreCase)) return "Поршень "+name.Substring(6);
        if(name.StartsWith("main bearing",StringComparison.OrdinalIgnoreCase)) return "Коренной подшипник "+name.Substring(12);
        if(name.StartsWith("radiator hose",StringComparison.OrdinalIgnoreCase)) return "Патрубок радиатора "+name.Substring(13);
        if(name.StartsWith("haybale",StringComparison.OrdinalIgnoreCase)) return "Тюк сена "+name.Substring(7);
        foreach(var pair in Sides)
        {
            string suffix=" "+pair[0]; if(!name.EndsWith(suffix,StringComparison.OrdinalIgnoreCase)) continue;
            string part=name.Substring(0,name.Length-suffix.Length), translated=part=="mudflap"?"Брызговик":part=="spindle"?"Поворотный кулак":part=="strut"?"Стойка":part=="steering rod"?"Рулевая тяга":part=="wishbone"?"Рычаг подвески":part=="trail arm"?"Продольный рычаг":null;
            if(translated!=null) return translated+" ("+pair[1]+")";
        }
        return name;
    }
}
