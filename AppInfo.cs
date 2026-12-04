namespace Pemail
{
    /// <summary>
    /// Единая точка изменения версии приложения. На эти константы ссылается
    /// Properties/AssemblyInfo.cs, поэтому номер версии меняется только здесь.
    /// </summary>
    public static class AppInfo
    {
        /// <summary>Версия приложения в формате major.minor.patch.</summary>
        public const string Version = "1.0.0";

        /// <summary>Полная версия для AssemblyVersion / AssemblyFileVersion.</summary>
        public const string VersionFull = "1.0.0.0";

        /// <summary>Короткая подпись в интерфейсе, например «v1.0.0».</summary>
        public const string DisplayVersion = "v" + Version;

        /// <summary>Подпись для подсказки, например «Pemail 1.0.0».</summary>
        public const string ProductVersion = "Pemail " + Version;
    }
}
