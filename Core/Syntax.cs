using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Vigie.Core
{
    public enum Tok : byte { Text, Comment, String, Number, Keyword, Type, Key, Constant, Variable, Tag, Attr, Section, Heading, Punct, Error, Warn, Ok, Added, Removed }

    public struct Span
    {
        public int Start, Length;
        public Tok Kind;
        public Span(int start, int length, Tok kind)
        {
            Start = start;
            Length = length;
            Kind = kind;
        }
    }

    /// <summary>
    /// Coloration d'un langage : une expression régulière par sorte de jeton, réunies en une seule, essayées dans l'ordre.
    /// Les blocs sur plusieurs lignes (commentaires /* */, chaînes """, blocs de code Markdown) passent d'une ligne à l'autre par un état.
    /// Ce n'est qu'un affichage : un fichier mal formé se colore mal, il ne se lit jamais autrement.
    /// </summary>
    public sealed class SyntaxLang
    {
        public string Name;
        public string[] Extensions = new string[0];
        public string[] FileNames = new string[0];
        /// <summary>Unité d'indentation de la touche Tab : null pour une vraie tabulation.</summary>
        public string Indent = "    ";
        /// <summary>Une ligne qui se termine par l'un de ces caractères ouvre un niveau d'indentation.</summary>
        public string Opens = "";

        private readonly List<(string Pattern, Tok Kind)> _rules = new List<(string, Tok)>();
        private readonly List<(string Open, string Close, Tok Kind)> _blocks = new List<(string, string, Tok)>();
        private Regex _all;
        private Regex[] _closers;
        private int _blockBase;

        public bool HasBlocks => _blocks.Count > 0;

        public SyntaxLang Rule(string pattern, Tok kind)
        {
            _rules.Add((pattern, kind));
            _all = null;
            return this;
        }

        /// <summary>Bloc sur plusieurs lignes, prioritaire sur les règles : open et close sont des textes littéraux.</summary>
        public SyntaxLang Block(string open, string close, Tok kind)
        {
            _blocks.Add((open, close, kind));
            _all = null;
            return this;
        }

        public SyntaxLang Words(Tok kind, string words, bool ignoreCase = false) =>
            Rule((ignoreCase ? "(?i)" : "") + @"(?<![\w$\-])(?:" + string.Join("|", words.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + @")(?![\w$])" + (ignoreCase ? "(?-i)" : ""), kind);

        private void Build()
        {
            if (_all != null)
            {
                return;
            }
            var parts = new List<string>();
            for (var i = 0; i < _blocks.Count; i++)
            {
                parts.Add("(?<b" + i + ">" + Regex.Escape(_blocks[i].Open) + ")");
            }
            for (var i = 0; i < _rules.Count; i++)
            {
                parts.Add("(?<r" + i + ">" + _rules[i].Pattern + ")");
            }
            _all = parts.Count == 0 ? null : new Regex(string.Join("|", parts), RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Multiline, Budget);
            _closers = _blocks.Select(b => new Regex(Regex.Escape(b.Close), RegexOptions.Compiled | RegexOptions.CultureInvariant, Budget)).ToArray();
            _blockBase = 1;
            if (_all == null)
            {
                _all = new Regex("(?!)");
            }
        }

        /// <summary>
        /// Jetons d'une ligne (sans son saut de ligne). state : 0 hors bloc, sinon numéro du bloc ouvert + 1, en entrée comme en sortie.
        /// </summary>
        public List<Span> Tokenize(string line, ref int state)
        {
            try
            {
                return Run(line, ref state);
            }
            // Un fichier fabriqué pour faire mouliner une expression ne fige pas l'éditeur : la ligne reste sans couleur.
            catch (RegexMatchTimeoutException)
            {
                return new List<Span>();
            }
        }

        private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(150);
        private const int MaxLine = 20000;

        private List<Span> Run(string line, ref int state)
        {
            Build();
            if (line.Length > MaxLine)
            {
                return new List<Span>();
            }
            var spans = new List<Span>();
            var pos = 0;
            if (state > 0)
            {
                var b = state - _blockBase;
                if (b < 0 || b >= _blocks.Count)
                {
                    state = 0;
                }
                else
                {
                    var end = _closers[b].Match(line);
                    if (!end.Success)
                    {
                        if (line.Length > 0)
                        {
                            spans.Add(new Span(0, line.Length, _blocks[b].Kind));
                        }
                        return spans;
                    }
                    pos = end.Index + end.Length;
                    spans.Add(new Span(0, pos, _blocks[b].Kind));
                    state = 0;
                }
            }

            while (pos < line.Length)
            {
                var m = _all.Match(line, pos);
                if (!m.Success)
                {
                    break;
                }
                if (m.Length == 0)
                {
                    pos = m.Index + 1;
                    continue;
                }
                var hit = false;
                for (var i = 0; i < _blocks.Count && !hit; i++)
                {
                    if (!m.Groups["b" + i].Success)
                    {
                        continue;
                    }
                    hit = true;
                    var after = m.Index + m.Length;
                    var end = _closers[i].Match(line, after);
                    if (!end.Success)
                    {
                        spans.Add(new Span(m.Index, line.Length - m.Index, _blocks[i].Kind));
                        state = i + _blockBase;
                        return spans;
                    }
                    spans.Add(new Span(m.Index, end.Index + end.Length - m.Index, _blocks[i].Kind));
                    pos = end.Index + end.Length;
                }
                if (hit)
                {
                    continue;
                }
                for (var i = 0; i < _rules.Count; i++)
                {
                    if (!m.Groups["r" + i].Success)
                    {
                        continue;
                    }
                    if (_rules[i].Kind != Tok.Text)
                    {
                        spans.Add(new Span(m.Index, m.Length, _rules[i].Kind));
                    }
                    break;
                }
                pos = m.Index + m.Length;
            }
            return spans;
        }

        public override string ToString() => Name;
    }

    public static class Syntax
    {
        private const string Num = @"(?<![\w.$])-?(?:0[xX][0-9a-fA-F_]+|0[bB][01_]+|\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?)[a-zA-Z%]{0,3}(?![\w.])";
        private const string Dq = @"""(?:[^""\\]|\\.)*""?";
        private const string Sq = @"'(?:[^'\\]|\\.)*'?";
        private const string Bq = @"`(?:[^`\\]|\\.)*`?";
        private const string HashComment = @"(?<![^\s;|&({])#.*$";
        private const string LineComment = @"//.*$";

        public static readonly SyntaxLang Plain = new SyntaxLang { Name = "Texte brut", Extensions = new[] { ".txt" } };

        public static readonly SyntaxLang Yaml = new SyntaxLang { Name = "YAML", Extensions = new[] { ".yml", ".yaml" }, Indent = "  ", Opens = ":" }
            .Rule(HashComment, Tok.Comment)
            .Rule(@"^(?:---|\.\.\.)(?=\s|$)", Tok.Keyword)
            .Rule(@"(?<=^\s*(?:-\s+)*)(?:""[^""]*""|'[^']*'|[^\s#'""{}\[\],&*!|>%@`\-][^#:]*?|-[^\s#:][^#:]*?)(?=\s*:(?:\s|$))", Tok.Key)
            .Rule(@"(?<=[{,]\s*)[\w.\-]+(?=\s*:(?:\s|$))", Tok.Key)
            .Rule(Dq, Tok.String)
            .Rule(@"'(?:[^']|'')*'?", Tok.String)
            .Rule(@"\$\{[^}\s]*\}?|\$\w+", Tok.Variable)
            .Rule(@"(?<=^|\s)[&*][\w\-.]+", Tok.Variable)
            .Rule(@"(?<=^|\s)!!?[\w\-/:.]*", Tok.Type)
            .Rule(@"(?<=:\s+|-\s+|^\s*)[|>][-+]?\d?(?=\s*(?:#.*)?$)", Tok.Keyword)
            .Words(Tok.Constant, "true false yes no on off null True False Yes No On Off Null TRUE FALSE NULL ~")
            .Rule(Num, Tok.Number)
            .Rule(@"^\s*(?:-\s+)*-(?=\s|$)", Tok.Punct)
            .Rule(@"\{\{[^}]*\}\}", Tok.Variable);

        public static readonly SyntaxLang Json = new SyntaxLang { Name = "JSON", Extensions = new[] { ".json", ".jsonc", ".json5", ".geojson", ".webmanifest", ".har", ".ipynb" }, FileNames = new[] { ".babelrc", ".eslintrc", "composer.lock" }, Indent = "  ", Opens = "{[" }
            .Block("/*", "*/", Tok.Comment)
            .Rule(LineComment, Tok.Comment)
            .Rule(@"""(?:[^""\\]|\\.)*""(?=\s*:)", Tok.Key)
            .Rule(Dq, Tok.String)
            .Words(Tok.Constant, "true false null")
            .Rule(Num, Tok.Number)
            .Rule(@"[{}\[\],:]", Tok.Punct);

        public static readonly SyntaxLang Ini = new SyntaxLang { Name = "INI / systemd / .env", Extensions = new[] { ".ini", ".cfg", ".cnf", ".properties", ".env", ".service", ".socket", ".timer", ".target", ".mount", ".network", ".netdev", ".link", ".desktop", ".editorconfig", ".gitconfig", ".npmrc", ".toml", ".inf", ".reg" }, FileNames = new[] { ".env", ".gitconfig", ".gitmodules", "my.cnf", "php.ini", "pyproject.toml", "Cargo.toml", ".npmrc" }, Indent = "    " }
            .Rule(@"^\s*[#;].*$", Tok.Comment)
            .Rule(@"^\s*\[[^\]\r\n]*\]+", Tok.Section)
            .Rule(@"(?<=^\s*(?:export\s+)?)[^\s=:#;\[][^=:\r\n]*?(?=\s*[=:])", Tok.Key)
            .Rule(Dq, Tok.String)
            .Rule(Sq, Tok.String)
            .Rule(@"\$\{[^}\s]*\}?|\$\w+|%[\w]+%?|%\{[^}]*\}", Tok.Variable)
            .Words(Tok.Constant, "true false yes no on off null none True False Yes No On Off")
            .Rule(Num, Tok.Number);

        public static readonly SyntaxLang Conf = new SyntaxLang { Name = "Configuration (nginx, Apache, sshd…)", Extensions = new[] { ".conf", ".config", ".rules", ".hcl", ".tf", ".tfvars", ".nomad", ".vcl" }, FileNames = new[] { "sshd_config", "ssh_config", "config", "hosts", "fstab", "crontab", "resolv.conf", "sudoers", "exports", "httpd.conf", "nginx.conf", "Caddyfile", "haproxy.cfg", "smb.conf", "named.conf", "interfaces", "authorized_keys", "known_hosts", "Vagrantfile.conf" }, Indent = "    ", Opens = "{" }
            .Rule(HashComment, Tok.Comment)
            .Rule(@"^\s*\[[^\]\r\n]*\]", Tok.Section)
            .Rule(@"</?[A-Za-z][\w\-]*[^>\r\n]*>", Tok.Section)
            .Rule(Dq, Tok.String)
            .Rule(Sq, Tok.String)
            .Rule(@"\$\{[^}\s]*\}?|\$[\w]+|%\{[^}]*\}", Tok.Variable)
            .Rule(@"(?<=^\s*)[A-Za-z_][\w.\-]*", Tok.Key)
            .Words(Tok.Constant, "on off yes no true false any all none default", true)
            .Rule(@"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?(?![\w.])", Tok.Number)
            .Rule(Num, Tok.Number)
            .Rule(@"[{};]", Tok.Punct);

        public static readonly SyntaxLang Shell = new SyntaxLang { Name = "Shell (bash, sh)", Extensions = new[] { ".sh", ".bash", ".zsh", ".ksh", ".ash", ".command", ".bats" }, FileNames = new[] { ".bashrc", ".bash_profile", ".bash_aliases", ".bash_logout", ".profile", ".zshrc", ".zprofile", ".zshenv", ".kshrc", "PKGBUILD", "APKBUILD", ".xinitrc", ".xprofile", "rc.local" }, Indent = "    ", Opens = "{" }
            .Rule(HashComment, Tok.Comment)
            .Rule(@"""(?:[^""\\]|\\.)*""?", Tok.String)
            .Rule(@"'[^']*'?", Tok.String)
            .Rule(Bq, Tok.String)
            .Rule(@"\$(?:\{[^}\r\n]*\}?|\(\(?|[A-Za-z_]\w*|[@#?$!*\-0-9])", Tok.Variable)
            .Words(Tok.Keyword, "if then else elif fi for while until do done case esac function in select return break continue local export readonly declare typeset source alias unalias unset shift exit trap set time coproc")
            .Words(Tok.Type, "echo printf cd pwd test read eval exec sudo grep sed awk cat ls cp mv rm mkdir chmod chown find xargs systemctl journalctl apt apt-get dnf yum pacman apk curl wget tar git docker kubectl ssh scp rsync sleep kill true false")
            .Rule(@"(?<=^\s*)[A-Za-z_]\w*(?==)", Tok.Key)
            .Rule(@"(?<=\s)--?[A-Za-z][\w\-]*", Tok.Attr)
            .Rule(Num, Tok.Number)
            .Rule(@"[|&;<>]+|\[\[?|\]\]?", Tok.Punct);

        public static readonly SyntaxLang Python = new SyntaxLang { Name = "Python", Extensions = new[] { ".py", ".pyw", ".pyi", ".wsgi", ".gyp" }, FileNames = new[] { "SConstruct", "SConscript", "wscript" }, Indent = "    ", Opens = ":" }
            .Block("\"\"\"", "\"\"\"", Tok.String)
            .Block("'''", "'''", Tok.String)
            .Rule(@"#.*$", Tok.Comment)
            .Rule(@"(?i:[rbuf]{0,2})" + Dq, Tok.String)
            .Rule(@"(?i:[rbuf]{0,2})" + Sq, Tok.String)
            .Rule(@"(?<=^\s*)@[\w.]+", Tok.Attr)
            .Words(Tok.Keyword, "and as assert async await break class continue def del elif else except finally for from global if import in is lambda nonlocal not or pass raise return try while with yield match case")
            .Words(Tok.Constant, "True False None self cls")
            .Words(Tok.Type, "print len range open str int float bool list dict set tuple object type isinstance super enumerate zip map filter sorted min max sum abs any all input format repr Exception ValueError KeyError TypeError")
            .Rule(Num, Tok.Number);

        public static readonly SyntaxLang Xml = new SyntaxLang { Name = "XML / HTML", Extensions = new[] { ".xml", ".html", ".htm", ".xhtml", ".svg", ".xsd", ".xsl", ".xslt", ".xaml", ".csproj", ".vbproj", ".props", ".targets", ".nuspec", ".plist", ".wsdl", ".rss", ".atom", ".kml", ".gpx", ".resx", ".vue", ".twig", ".jinja", ".j2", ".tpl" }, FileNames = new[] { "web.config", "app.config", "pom.xml" }, Indent = "  " }
            .Block("<!--", "-->", Tok.Comment)
            .Block("<![CDATA[", "]]>", Tok.String)
            .Rule(@"<\?[\w\-]+|\?>|<![A-Za-z]+", Tok.Keyword)
            .Rule(@"</?[A-Za-z_][\w:.\-]*|/?>", Tok.Tag)
            .Rule(@"(?<=\s)[A-Za-z_:@][\w:.\-]*(?=\s*=)", Tok.Attr)
            .Rule(@"""[^""]*""?|'[^']*'?", Tok.String)
            .Rule(@"&#?\w+;", Tok.Constant)
            .Rule(@"\{\{[^}]*\}\}|\{%[^%]*%\}", Tok.Variable);

        public static readonly SyntaxLang Docker = new SyntaxLang { Name = "Dockerfile", Extensions = new[] { ".dockerfile", ".containerfile" }, FileNames = new[] { "Dockerfile", "Containerfile" }, Indent = "    " }
            .Rule(@"^\s*#.*$", Tok.Comment)
            .Rule(@"(?i)(?<=^\s*)(?:FROM|RUN|CMD|LABEL|MAINTAINER|EXPOSE|ENV|ADD|COPY|ENTRYPOINT|VOLUME|USER|WORKDIR|ARG|ONBUILD|STOPSIGNAL|HEALTHCHECK|SHELL)\b(?-i)", Tok.Keyword)
            .Rule(@"(?i)(?<=\s)AS(?=\s)(?-i)", Tok.Keyword)
            .Rule(Dq, Tok.String)
            .Rule(@"'[^']*'?", Tok.String)
            .Rule(@"\$\{[^}\s]*\}?|\$\w+", Tok.Variable)
            .Rule(@"(?<=\s)--[\w\-]+(?:=\S*)?", Tok.Attr)
            .Rule(@"&&|\\$|\|\|?|;", Tok.Punct)
            .Rule(Num, Tok.Number);

        public static readonly SyntaxLang Markdown = new SyntaxLang { Name = "Markdown", Extensions = new[] { ".md", ".markdown", ".mdown", ".mkd", ".rst" }, FileNames = new[] { "README", "CHANGELOG", "LICENSE" }, Indent = "  " }
            .Block("```", "```", Tok.String)
            .Rule(@"^\s{0,3}#{1,6}\s.*$|^\s*(?:=+|-{3,})\s*$", Tok.Heading)
            .Rule(@"^\s*>.*$", Tok.Comment)
            .Rule(@"`[^`]+`", Tok.String)
            .Rule(@"!?\[[^\]]*\]\([^)]*\)|<https?://[^>]+>", Tok.Type)
            .Rule(@"\*\*[^*]+\*\*|__[^_]+__", Tok.Keyword)
            .Rule(@"(?<![\w*])\*[^*\s][^*]*\*(?!\*)|(?<!\w)_[^_\s][^_]*_(?!\w)", Tok.Attr)
            .Rule(@"^\s*(?:[-*+]|\d+[.)])(?=\s)", Tok.Punct)
            .Rule(@"^\s*\|.*\|\s*$", Tok.Constant);

        public static readonly SyntaxLang Sql = new SyntaxLang { Name = "SQL", Extensions = new[] { ".sql", ".ddl", ".dml", ".psql", ".mysql" }, Indent = "    " }
            .Block("/*", "*/", Tok.Comment)
            .Rule(@"--.*$|#.*$", Tok.Comment)
            .Rule(@"'(?:[^']|'')*'?", Tok.String)
            .Rule(@"""[^""]*""?|`[^`]*`?", Tok.Key)
            .Words(Tok.Keyword, "select from where and or not insert into values update set delete create alter drop table view index database schema primary key foreign references join inner left right outer full cross on as group by order having limit offset union all distinct case when then else end is null like in between exists grant revoke begin commit rollback transaction if procedure function trigger returns return declare default constraint unique check cascade with recursive explain analyze use show truncate", true)
            .Words(Tok.Type, "int integer bigint smallint tinyint serial bigserial varchar char text boolean bool date time timestamp timestamptz datetime float real double decimal numeric json jsonb uuid blob bytea", true)
            .Words(Tok.Constant, "true false null current_timestamp now", true)
            .Rule(@"[@:$]\w+", Tok.Variable)
            .Rule(Num, Tok.Number);

        private const string CKeywords = "abstract as async await break case catch class const continue default delete do else enum export extends final finally for foreach from func function go goto if implements import in instanceof interface let match mod namespace new package private protected public readonly return static struct super switch this throw throws try type typeof use using var void while with yield fn impl pub mut loop where trait defer select chan map range fallthrough def val object override sealed internal virtual extern unsafe lock fixed out ref params base when is echo require require_once include include_once elseif endif endforeach endwhile";
        private const string CTypes = "int long short byte char float double bool boolean string String void uint ulong ushort sbyte decimal object any number bigint symbol never unknown i8 i16 i32 i64 u8 u16 u32 u64 f32 f64 usize isize str Vec Option Result Some Ok Err List Map Set Array Promise Error Object";

        public static readonly SyntaxLang CLike = new SyntaxLang { Name = "JavaScript / C / Go / PHP…", Extensions = new[] { ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".java", ".c", ".h", ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".cs", ".go", ".rs", ".php", ".kt", ".kts", ".swift", ".scala", ".dart", ".groovy", ".gradle", ".m", ".proto", ".zig", ".v", ".jenkinsfile" }, FileNames = new[] { "Jenkinsfile" }, Indent = "    ", Opens = "{[(" }
            .Block("/*", "*/", Tok.Comment)
            .Rule(LineComment, Tok.Comment)
            .Rule(@"(?<=^\s*)#\s*\w+.*$", Tok.Keyword)
            .Rule(Dq, Tok.String)
            .Rule(Sq, Tok.String)
            .Rule(Bq, Tok.String)
            .Rule(@"\$[A-Za-z_]\w*", Tok.Variable)
            .Rule(@"(?<=^\s*|\s)@[A-Za-z_][\w.]*", Tok.Attr)
            .Words(Tok.Keyword, CKeywords)
            .Words(Tok.Type, CTypes)
            .Words(Tok.Constant, "true false null undefined nil NULL nullptr NaN Infinity None self")
            .Rule(Num, Tok.Number);

        public static readonly SyntaxLang Css = new SyntaxLang { Name = "CSS / SCSS", Extensions = new[] { ".css", ".scss", ".sass", ".less", ".styl" }, Indent = "  ", Opens = "{" }
            .Block("/*", "*/", Tok.Comment)
            .Rule(@"(?<=^|\s)//.*$", Tok.Comment)
            .Rule(@"@[\w\-]+", Tok.Keyword)
            .Rule(@"\$[\w\-]+|--[\w\-]+|var\(", Tok.Variable)
            .Rule(@"(?<=[{;]\s*|^\s*)[\w\-]+(?=\s*:[^:])", Tok.Key)
            .Rule(@"#[0-9a-fA-F]{3,8}\b", Tok.Constant)
            .Rule(Dq, Tok.String)
            .Rule(Sq, Tok.String)
            .Rule(@"!important", Tok.Keyword)
            .Rule(@"(?<![\w\-])-?\d*\.?\d+(?:px|em|rem|%|vh|vw|vmin|vmax|s|ms|deg|fr|ch|ex|pt|cm|mm|in)?(?![\w\-])", Tok.Number)
            .Rule(@"[.#][A-Za-z_\-][\w\-]*|::?[\w\-]+", Tok.Type);

        public static readonly SyntaxLang PowerShell = new SyntaxLang { Name = "PowerShell", Extensions = new[] { ".ps1", ".psm1", ".psd1" }, Indent = "    ", Opens = "{(" }
            .Block("<#", "#>", Tok.Comment)
            .Rule(@"#.*$", Tok.Comment)
            .Rule(@"@?""(?:[^""`]|`.)*""?", Tok.String)
            .Rule(@"@?'(?:[^']|'')*'?", Tok.String)
            .Rule(@"\$(?:\{[^}]*\}|[\w:]+)", Tok.Variable)
            .Words(Tok.Keyword, "begin break catch class continue data define do dynamicparam else elseif end exit filter finally for foreach from function if in param process return switch throw trap try until using var while", true)
            .Rule(@"\b[A-Za-z]+-[A-Za-z]+\b", Tok.Type)
            .Rule(@"(?<=\s)-[A-Za-z][\w]*", Tok.Attr)
            .Rule(@"\[[\w.]+\]", Tok.Type)
            .Rule(Num, Tok.Number);

        public static readonly SyntaxLang Make = new SyntaxLang { Name = "Makefile", Extensions = new[] { ".mk", ".mak" }, FileNames = new[] { "Makefile", "makefile", "GNUmakefile" }, Indent = null }
            .Rule(@"#.*$", Tok.Comment)
            .Rule(@"\$\([^)]*\)?|\$\{[^}]*\}?|\$[@<^*?%+]", Tok.Variable)
            .Rule(@"^[\w.\-/ %$()]+(?=\s*::?(?!=))", Tok.Key)
            .Rule(@"^\s*[\w.\-]+(?=\s*[:+?]?=)", Tok.Attr)
            .Words(Tok.Keyword, "ifeq ifneq ifdef ifndef else endif include define endef export override .PHONY")
            .Rule(Dq, Tok.String)
            .Rule(Sq, Tok.String);

        public static readonly SyntaxLang Log = new SyntaxLang { Name = "Journal (log)", Extensions = new[] { ".log", ".out", ".err" }, FileNames = new[] { "syslog", "messages", "dmesg", "auth.log", "kern.log" }, Indent = "    " }
            .Rule(@"\b\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:[.,]\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?\b|^[A-Z][a-z]{2}\s+\d{1,2}\s\d{2}:\d{2}:\d{2}|\b\d{2}:\d{2}:\d{2}\b", Tok.Comment)
            .Rule(@"(?i)\b(?:errors?|err|fail(?:ed|ure)?|fatal|crit(?:ical)?|emerg|alert|denied|refused|panic|exception|traceback|invalid|timed?[ -]?out)\b(?-i)", Tok.Error)
            .Rule(@"(?i)\b(?:warn(?:ing)?|deprecated|notice)\b(?-i)", Tok.Warn)
            .Rule(@"(?i)\b(?:ok|success(?:ful)?|succeeded|done|started|accepted|info)\b(?-i)", Tok.Ok)
            .Rule(@"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?(?![\w.])", Tok.Type)
            .Rule(@"\b(?:https?|ftp)://\S+", Tok.Type)
            .Rule(@"(?<=\s)[\w\-.]+(?:\[\d+\])?(?=:\s)", Tok.Key)
            .Rule(Dq, Tok.String);

        public static readonly SyntaxLang Diff = new SyntaxLang { Name = "Diff / patch", Extensions = new[] { ".diff", ".patch", ".rej" }, Indent = "    " }
            .Rule(@"^(?:\+\+\+|---|diff |index ).*$", Tok.Heading)
            .Rule(@"^@@.*$", Tok.Type)
            .Rule(@"^\+.*$", Tok.Added)
            .Rule(@"^-.*$", Tok.Removed);

        public static readonly IReadOnlyList<SyntaxLang> All = new[] { Plain, Yaml, Json, Ini, Conf, Shell, Python, Docker, Xml, Markdown, Sql, CLike, Css, PowerShell, Make, Log, Diff };

        /// <summary>Langage d'après le nom du fichier, puis la première ligne (#!/bin/bash, &lt;?xml…).</summary>
        public static SyntaxLang Detect(string fileName, string firstLine)
        {
            var name = Path.GetFileName(fileName ?? "");
            var ext = Path.GetExtension(name).ToLowerInvariant();
            var byName = All.FirstOrDefault(l => l.FileNames.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)));
            if (byName != null)
            {
                return byName;
            }
            if (name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Containerfile", StringComparison.OrdinalIgnoreCase))
            {
                return Docker;
            }
            if (name.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase) || name.StartsWith("compose.", StringComparison.OrdinalIgnoreCase))
            {
                return Yaml;
            }
            if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
            {
                return Ini;
            }
            if (ext.Length > 0)
            {
                var byExt = All.FirstOrDefault(l => l.Extensions.Contains(ext));
                if (byExt != null)
                {
                    return byExt;
                }
            }
            var head = (firstLine ?? "").TrimStart('﻿').Trim();
            if (head.StartsWith("#!", StringComparison.Ordinal))
            {
                if (Regex.IsMatch(head, @"python"))
                {
                    return Python;
                }
                if (Regex.IsMatch(head, @"\b(?:ba|z|k|da|a)?sh\b|busybox"))
                {
                    return Shell;
                }
                if (Regex.IsMatch(head, @"\bpwsh\b"))
                {
                    return PowerShell;
                }
                if (Regex.IsMatch(head, @"\bnode\b"))
                {
                    return CLike;
                }
            }
            if (head.StartsWith("<?xml", StringComparison.Ordinal) || head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                return Xml;
            }
            if (head.StartsWith("{", StringComparison.Ordinal) || head.StartsWith("[{", StringComparison.Ordinal))
            {
                return Json;
            }
            if (head == "---" || head.StartsWith("%YAML", StringComparison.Ordinal))
            {
                return Yaml;
            }
            if (ext == ".d" || name.EndsWith("rc", StringComparison.Ordinal))
            {
                return Conf;
            }
            return Plain;
        }

        /// <summary>Le fichier se lit comme du texte : connu par son nom, ou sans extension (configurations Unix).</summary>
        public static bool LooksText(string fileName)
        {
            var name = Path.GetFileName(fileName ?? "");
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext.Length == 0 || name.StartsWith(".", StringComparison.Ordinal))
            {
                return true;
            }
            if (Detect(name, null) != Plain)
            {
                return true;
            }
            return TextExt.Contains(ext);
        }

        private static readonly HashSet<string> TextExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".csv", ".tsv", ".list", ".lst", ".pem", ".crt", ".cer", ".pub", ".key", ".csr", ".asc", ".sig", ".gitignore", ".dockerignore",
            ".lock", ".sum", ".mod", ".bak", ".orig", ".old", ".dist", ".sample", ".example", ".default", ".local", ".tmpl", ".template", ".in",
            ".rb", ".pl", ".pm", ".lua", ".r", ".tcl", ".awk", ".sed", ".vim", ".el", ".clj", ".ex", ".exs", ".erl", ".hs", ".ml", ".nix", ".bat", ".cmd", ".vbs",
        };
    }
}
