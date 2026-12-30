using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

partial class Tool
{
    // Windows Spell Checking API uses the user's installed dictionaries.
    [ComImport,Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellCheckerFactory
    {
        void get_SupportedLanguages(out IntPtr languages);
        void IsSupported([MarshalAs(UnmanagedType.LPWStr)] string language,out int supported);
        void CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string language,out ISpellChecker checker);
    }

    [ComImport,Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellChecker
    {
        void get_LanguageTag([MarshalAs(UnmanagedType.LPWStr)] out string language);
        void Check([MarshalAs(UnmanagedType.LPWStr)] string text,out ISpellingErrors errors);
    }

    [ComImport,Guid("803E3BD4-2828-4410-8290-418D1D73C762"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellingErrors
    {
        [PreserveSig] int Next([MarshalAs(UnmanagedType.IUnknown)] out object error);
    }

    static readonly Guid SpellCheckerFactory=new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC");

    static void ReleaseSpelling(object value)
    {
        if(value!=null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    static bool? DictionaryWord(ISpellCheckerFactory factory,string language,string word)
    {
        ISpellChecker checker=null;
        ISpellingErrors errors=null;
        object error=null;
        try
        {
            int supported;
            factory.IsSupported(language,out supported);
            if(supported==0) return null;
            factory.CreateSpellChecker(language,out checker);
            checker.Check(word,out errors);
            int next=errors.Next(out error);
            if(next<0) Marshal.ThrowExceptionForHR(next);
            return next==1;
        }
        finally
        {
            ReleaseSpelling(error);
            ReleaseSpelling(errors);
            ReleaseSpelling(checker);
        }
    }

    static bool SpellingCorrection(string text)
    {
        if(Hint(text)!=null) return true;
        string original=text.TrimEnd(' ');
        if(!Regex.IsMatch(original,@"^(?:[a-zA-Z]{4,28}|[а-яА-ЯёЁ]{4,28})$")) return false;
        if(original.Length>1 && original==original.ToUpperInvariant()) return false;
        bool russian=Regex.IsMatch(original,"[а-яё]",RegexOptions.IgnoreCase);
        string replacement=Swap(original);
        if(!Regex.IsMatch(replacement,russian ? @"^[a-zA-Z]+$" : @"^[а-яА-ЯёЁ]+$")) return false;

        object instance=null;
        try
        {
            var type=Type.GetTypeFromCLSID(SpellCheckerFactory);
            instance=Activator.CreateInstance(type);
            var checker=(ISpellCheckerFactory)instance;
            return DictionaryWord(checker,russian?"ru-RU":"en-US",original.ToLowerInvariant())==false &&
                DictionaryWord(checker,russian?"en-US":"ru-RU",replacement.ToLowerInvariant())==true;
        }
        catch(COMException) { return false; }
        catch(InvalidCastException) { return false; }
        finally { ReleaseSpelling(instance); }
    }
}
