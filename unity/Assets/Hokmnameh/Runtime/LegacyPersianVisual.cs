using System;
using System.Collections.Generic;
using System.Text;

namespace Hokmnameh.Unity
{
    // A shaped visual run has meaning only as a complete single line.
    // Unity supplies the observations; this portable predicate never guesses
    // character widths, wrapping or actual device appearance.
    internal static class LegacyPersianLinePolicy
    {
        internal static bool WholeRun(int expectedCharacters,int visibleCharacters,int lineCount,bool insideRect)
            =>expectedCharacters>0&&visibleCharacters>=expectedCharacters&&lineCount==1&&insideRect;
    }

    // Deliberately bounded visual-order adapter for single-line legacy Unity
    // Text/IMGUI, not a UAX #9 implementation. Logical records and accessibility
    // strings remain untouched. Reject unhandled marks, controls and scripts.
    internal static class LegacyPersianVisual
    {
        private readonly struct Forms
        {
            internal readonly char Isolated, Final, Initial, Medial;
            internal Forms(char iso,char final,char initial,char medial)
            {Isolated=iso;Final=final;Initial=initial;Medial=medial;}
            internal bool Right => Final!='\0';
            internal bool Left => Initial!='\0';
            internal char Select(bool prior,bool next)=>prior?(next?Medial:Final):(next?Initial:Isolated);
        }
        private static Forms Letter(char c)
        {
            switch(c)
            {
                case '\u0621': return new Forms('\ufe80','\u0000','\u0000','\u0000');
                case '\u0622': return new Forms('\ufe81','\ufe82','\u0000','\u0000');
                case '\u0623': return new Forms('\ufe83','\ufe84','\u0000','\u0000');
                case '\u0624': return new Forms('\ufe85','\ufe86','\u0000','\u0000');
                case '\u0625': return new Forms('\ufe87','\ufe88','\u0000','\u0000');
                case '\u0626': return new Forms('\ufe89','\ufe8a','\ufe8b','\ufe8c');
                case '\u0627': return new Forms('\ufe8d','\ufe8e','\u0000','\u0000');
                case '\u0628': return new Forms('\ufe8f','\ufe90','\ufe91','\ufe92');
                case '\u062a': return new Forms('\ufe95','\ufe96','\ufe97','\ufe98');
                case '\u062b': return new Forms('\ufe99','\ufe9a','\ufe9b','\ufe9c');
                case '\u062c': return new Forms('\ufe9d','\ufe9e','\ufe9f','\ufea0');
                case '\u062d': return new Forms('\ufea1','\ufea2','\ufea3','\ufea4');
                case '\u062e': return new Forms('\ufea5','\ufea6','\ufea7','\ufea8');
                case '\u062f': return new Forms('\ufea9','\ufeaa','\u0000','\u0000');
                case '\u0630': return new Forms('\ufeab','\ufeac','\u0000','\u0000');
                case '\u0631': return new Forms('\ufead','\ufeae','\u0000','\u0000');
                case '\u0632': return new Forms('\ufeaf','\ufeb0','\u0000','\u0000');
                case '\u0698': return new Forms('\ufb8a','\ufb8b','\u0000','\u0000');
                case '\u0633': return new Forms('\ufeb1','\ufeb2','\ufeb3','\ufeb4');
                case '\u0634': return new Forms('\ufeb5','\ufeb6','\ufeb7','\ufeb8');
                case '\u0635': return new Forms('\ufeb9','\ufeba','\ufebb','\ufebc');
                case '\u0636': return new Forms('\ufebd','\ufebe','\ufebf','\ufec0');
                case '\u0637': return new Forms('\ufec1','\ufec2','\ufec3','\ufec4');
                case '\u0638': return new Forms('\ufec5','\ufec6','\ufec7','\ufec8');
                case '\u0639': return new Forms('\ufec9','\ufeca','\ufecb','\ufecc');
                case '\u063a': return new Forms('\ufecd','\ufece','\ufecf','\ufed0');
                case '\u0641': return new Forms('\ufed1','\ufed2','\ufed3','\ufed4');
                case '\u0642': return new Forms('\ufed5','\ufed6','\ufed7','\ufed8');
                case '\u0643': return new Forms('\ufed9','\ufeda','\ufedb','\ufedc');
                case '\u0644': return new Forms('\ufedd','\ufede','\ufedf','\ufee0');
                case '\u0645': return new Forms('\ufee1','\ufee2','\ufee3','\ufee4');
                case '\u0646': return new Forms('\ufee5','\ufee6','\ufee7','\ufee8');
                case '\u0647': return new Forms('\ufee9','\ufeea','\ufeeb','\ufeec');
                case '\u0648': return new Forms('\ufeed','\ufeee','\u0000','\u0000');
                case '\u064a': return new Forms('\ufef1','\ufef2','\ufef3','\ufef4');
                case '\u0649': return new Forms('\ufeef','\ufef0','\ufbe8','\ufbe9');
                case '\u0629': return new Forms('\ufe93','\ufe94','\u0000','\u0000');
                case '\u067e': return new Forms('\ufb56','\ufb57','\ufb58','\ufb59');
                case '\u0686': return new Forms('\ufb7a','\ufb7b','\ufb7c','\ufb7d');
                case '\u06af': return new Forms('\ufb92','\ufb93','\ufb94','\ufb95');
                case '\u06a9': return new Forms('\ufb8e','\ufb8f','\ufb90','\ufb91');
                case '\u06cc': return new Forms('\ufbfc','\ufbfd','\ufbfe','\ufbff');
                case '\u06d5': return new Forms('\u06d5','\u0000','\u0000','\u0000');
                default:return default;
            }
        }
        internal static bool NeedsFont(string value)
        {
            if(value==null)return false;
            for(int i=0;i<value.Length;i++)
            {
                char c=value[i];
                if(c>='\u0600'&&c<='\u06ff'||c>='\u0750'&&c<='\u077f'||
                    c>='\u0870'&&c<='\u08ff'||c>='\ufb50'&&c<='\ufdff'||c>='\ufe70'&&c<='\ufeff'||
                    c=='\u200c'||c=='\u200d')return true;
                // Unsupported Arabic supplementary blocks must not bypass
                // the bounded renderer into the arbitrary legacy fallback.
                if(char.IsHighSurrogate(c))
                {
                    if(i+1>=value.Length||!char.IsLowSurrogate(value[i+1]))return true;
                    int scalar=char.ConvertToUtf32(c,value[++i]);
                    if(scalar>=0x10ec0&&scalar<=0x10eff||scalar>=0x1ee00&&scalar<=0x1eeff)return true;
                }
                else if(char.IsLowSurrogate(c))return true;
            }
            return false;
        }
        private static bool Digit(char c)=>c>='0'&&c<='9'||c>='\u0660'&&c<='\u0669'||c>='\u06f0'&&c<='\u06f9';
        private static bool Latin(char c)=>c>='A'&&c<='Z'||c>='a'&&c<='z';
        private static bool LeftToken(char c)=>Digit(c)||Latin(c)||"-_./:·—–✓…٪٫٬%".IndexOf(c)>=0;
        private static char LamAlef(char c,bool prior)
        {
            int glyph=c=='\u0622'?0xfef5:c=='\u0623'?0xfef7:c=='\u0625'?0xfef9:c=='\u0627'?0xfefb:0;
            return glyph==0?'\0':(char)(glyph+(prior?1:0));
        }
        private static bool ArabicWord(string word,out string visual)
        {
            visual=string.Empty;
            var shaped=new List<char>(word.Length);
            for(int i=0;i<word.Length;i++)
            {
                if(word[i]=='\u200c')
                {
                    if(i==0||i==word.Length-1||Letter(word[i-1]).Isolated=='\0'||Letter(word[i+1]).Isolated=='\0')return false;
                    continue;
                }
                var form=Letter(word[i]);
                if(form.Isolated=='\0')return false;
                bool prior=i>0&&Letter(word[i-1]).Left&&form.Right;
                if(word[i]=='\u0644'&&i+1<word.Length)
                {
                    var pair=LamAlef(word[i+1],prior);
                    if(pair!='\0'){shaped.Add(pair);i++;continue;}
                }
                bool next=i+1<word.Length&&form.Left&&Letter(word[i+1]).Right;
                char result=form.Select(prior,next);
                if(result=='\0')return false;
                shaped.Add(result);
            }
            shaped.Reverse();visual=new string(shaped.ToArray());return shaped.Count>0;
        }

        // Supported grammar: space-separated Arabic/Persian words (including
        // internal ZWNJ), or left-to-right ASCII/decimal words. No ambiguous
        // punctuation adjoining RTL words, explicit directional controls, emoji
        // or unhandled combining marks. Within a direction run preserve LTR word order.
        internal static bool TryShape(string logical,out string visual,int limit=128)
        {
            visual=string.Empty;
            if(!DisplayLabelPolicy.IsSafe(logical,limit)||logical.Trim()!=logical)return false;
            // Canonical composition only: e.g. ALEF + HAMZA becomes the
            // same reviewed glyph as precomposed ALEF WITH HAMZA. Logical
            // identity/accessibility and the original length check stay intact.
            var words=logical.Normalize(NormalizationForm.FormC).Split(' ');
            var runs=new List<(bool rtl,List<string> words)>();
            bool? baseRtl=null;
            foreach(string word in words)
            {
                if(word.Length==0)return false; // no collapsing logical spaces
                bool rtl=Letter(word[0]).Isolated!='\0';
                string shaped=word;
                if(rtl)
                {
                    if(!ArabicWord(word,out shaped))return false;
                    if(!baseRtl.HasValue)baseRtl=true;
                }
                else
                {
                    foreach(char c in word)
                    {
                        if(!LeftToken(c))return false;
                        if(Latin(c)&&!baseRtl.HasValue)baseRtl=false;
                    }
                }
                if(runs.Count==0||runs[runs.Count-1].rtl!=rtl)
                    runs.Add((rtl,new List<string>()));
                runs[runs.Count-1].words.Add(shaped);
            }
            if(baseRtl==true)runs.Reverse();
            var parts=new List<string>();
            foreach(var run in runs)
            {
                if(run.rtl)run.words.Reverse();
                parts.Add(string.Join(" ",run.words));
            }
            visual=string.Join(" ",parts);
            return visual.Length>0;
        }
    }
}
