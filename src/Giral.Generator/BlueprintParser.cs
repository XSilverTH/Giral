#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Giral.Generator;

internal static class BlueprintParser
{
    private static readonly string[] DefaultNativeLookupNamespaces =
    {
        "Gtk", "Adw", "Gio", "Gdk", "Gsk", "Pango", "GObject", "GLib", "GdkPixbuf", "Graphene", "Atk", "Soup", "Cairo"
    };

    internal static XElement Parse(
        string sourceText,
        string logicalSource,
        string resourcePath,
        Compilation compilation,
        NativeTypeCatalog nativeCatalog)
    {
        var tokens = Tokenize(sourceText);
        var parser = new Parser(tokens, compilation, nativeCatalog);
        return parser.ParseInterface(logicalSource, resourcePath);
    }

    private enum TokenKind
    {
        Eof,
        Identifier,
        Number,
        String,
        Arrow,
        DoubleColon,
        LBrace,
        RBrace,
        LParen,
        RParen,
        LBracket,
        RBracket,
        LAngle,
        RAngle,
        Colon,
        Semicolon,
        Comma,
        Dot,
        Dollar,
        Pipe,
        Equals
    }

    private readonly struct Token
    {
        public Token(TokenKind kind, string text, int line)
        {
            Kind = kind;
            Text = text;
            Line = line;
        }

        public TokenKind Kind { get; }
        public string Text { get; }
        public int Line { get; }
    }

    private static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        var i = 0;
        var line = 1;
        var len = source.Length;

        while (i < len)
        {
            var c = source[i];
            if (c == '\r')
            {
                if (i + 1 < len && source[i + 1] == '\n')
                    i++;
                i++;
                line++;
                continue;
            }
            if (c == '\n')
            {
                i++;
                line++;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < len)
            {
                if (source[i + 1] == '/')
                {
                    i += 2;
                    while (i < len && source[i] != '\n' && source[i] != '\r')
                        i++;
                    continue;
                }
                if (source[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < len && !(source[i] == '*' && source[i + 1] == '/'))
                    {
                        if (source[i] == '\r')
                        {
                            if (i + 1 < len && source[i + 1] == '\n')
                                i++;
                            line++;
                        }
                        else if (source[i] == '\n')
                        {
                            line++;
                        }
                        i++;
                    }
                    i = Math.Min(len, i + 2);
                    continue;
                }
            }

            if (c == '"' || c == '\'')
            {
                var quote = c;
                var startLine = line;
                i++;
                var sb = new StringBuilder();
                while (i < len && source[i] != quote)
                {
                    var ch = source[i];
                    if (ch == '\\' && i + 1 < len)
                    {
                        i++;
                        var esc = source[i];
                        switch (esc)
                        {
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case '\\': sb.Append('\\'); break;
                            case '"': sb.Append('"'); break;
                            case '\'': sb.Append('\''); break;
                            case '0': sb.Append('\0'); break;
                            case 'x' when i + 2 < len:
                                if (int.TryParse(source.Substring(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexByte))
                                {
                                    sb.Append((char)hexByte);
                                    i += 2;
                                }
                                else
                                {
                                    sb.Append('x');
                                }
                                break;
                            case 'u' when i + 4 < len:
                                if (int.TryParse(source.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexChar))
                                {
                                    sb.Append((char)hexChar);
                                    i += 4;
                                }
                                else
                                {
                                    sb.Append('u');
                                }
                                break;
                            case '\r':
                                if (i + 1 < len && source[i + 1] == '\n')
                                    i++;
                                line++;
                                break;
                            case '\n':
                                line++;
                                break;
                            default:
                                sb.Append(esc);
                                break;
                        }
                        i++;
                        continue;
                    }

                    if (ch == '\r')
                    {
                        if (i + 1 < len && source[i + 1] == '\n')
                            i++;
                        line++;
                        sb.Append('\n');
                        i++;
                        continue;
                    }
                    if (ch == '\n')
                    {
                        line++;
                    }
                    sb.Append(ch);
                    i++;
                }
                if (i < len && source[i] == quote)
                    i++;
                tokens.Add(new Token(TokenKind.String, sb.ToString(), startLine));
                continue;
            }

            if (c == '=' && i + 1 < len && source[i + 1] == '>')
            {
                tokens.Add(new Token(TokenKind.Arrow, "=>", line));
                i += 2;
                continue;
            }
            if (c == ':' && i + 1 < len && source[i + 1] == ':')
            {
                tokens.Add(new Token(TokenKind.DoubleColon, "::", line));
                i += 2;
                continue;
            }

            if ((c == '-' && i + 1 < len && char.IsDigit(source[i + 1])) || char.IsDigit(c))
            {
                var start = i;
                if (c == '-')
                    i++;
                while (i < len && (char.IsDigit(source[i]) || source[i] == '.'))
                    i++;
                tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), line));
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var start = i;
                i++;
                while (i < len && IsIdentifierPart(source[i]))
                    i++;
                tokens.Add(new Token(TokenKind.Identifier, source.Substring(start, i - start), line));
                continue;
            }

            TokenKind? punct = c switch
            {
                '{' => TokenKind.LBrace,
                '}' => TokenKind.RBrace,
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '[' => TokenKind.LBracket,
                ']' => TokenKind.RBracket,
                '<' => TokenKind.LAngle,
                '>' => TokenKind.RAngle,
                ':' => TokenKind.Colon,
                ';' => TokenKind.Semicolon,
                ',' => TokenKind.Comma,
                '.' => TokenKind.Dot,
                '$' => TokenKind.Dollar,
                '|' => TokenKind.Pipe,
                '=' => TokenKind.Equals,
                _ => null
            };
            if (punct.HasValue)
                tokens.Add(new Token(punct.Value, c.ToString(), line));
            i++;
        }

        tokens.Add(new Token(TokenKind.Eof, "", line));
        return tokens;
    }

    private static bool IsIdentifierStart(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool IsIdentifierPart(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-';

    private sealed class Parser
    {
        private readonly List<Token> tokens;
        private readonly Compilation compilation;
        private readonly NativeTypeCatalog nativeCatalog;
        private readonly List<string> usingNamespaces = new();
        private int pos;

        public Parser(List<Token> tokens, Compilation compilation, NativeTypeCatalog nativeCatalog)
        {
            this.tokens = tokens;
            this.compilation = compilation;
            this.nativeCatalog = nativeCatalog;
        }

        private Token Current => pos < tokens.Count ? tokens[pos] : tokens[tokens.Count - 1];

        private Token Peek(int offset)
        {
            var idx = pos + offset;
            return idx >= 0 && idx < tokens.Count ? tokens[idx] : tokens[tokens.Count - 1];
        }

        private Token Advance()
        {
            var tok = Current;
            if (pos < tokens.Count - 1)
                pos++;
            return tok;
        }

        private bool Match(TokenKind kind)
        {
            if (Current.Kind != kind)
                return false;
            Advance();
            return true;
        }

        public XElement ParseInterface(string logicalSource, string resourcePath)
        {
            var root = new XElement(
                "interface",
                new XAttribute("giral-source", logicalSource.Replace('\\', '/')),
                new XAttribute("giral-resource", resourcePath));

            while (Current.Kind != TokenKind.Eof)
            {
                if (Current.Kind == TokenKind.Identifier && Current.Text == "using")
                {
                    ParseUsing();
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "translation-domain")
                {
                    Advance();
                    if (Current.Kind == TokenKind.String)
                        ParseStringConcat();
                    Match(TokenKind.Semicolon);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "template")
                {
                    if (TryParseTemplate() is { } template)
                        root.Add(template);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "menu")
                {
                    if (TryParseMenu() is { } menu)
                        root.Add(menu);
                    continue;
                }
                if (LooksLikeObjectStart())
                {
                    if (TryParseObject(templateClass: null) is { } obj)
                        root.Add(obj);
                    continue;
                }
                if (Current.Kind == TokenKind.Semicolon)
                {
                    Advance();
                    continue;
                }

                // Recover forward across unexpected top-level tokens
                Advance();
            }

            if (!root.Elements("template").Any())
                AssignSyntheticIds(root);

            return root;
        }

        private void ParseUsing()
        {
            Advance(); // 'using'
            if (Current.Kind != TokenKind.Identifier)
            {
                RecoverToSemicolonOrBrace();
                return;
            }
            var ns = Advance().Text;
            if (!usingNamespaces.Contains(ns, StringComparer.Ordinal))
                usingNamespaces.Add(ns);

            while (Current.Kind is TokenKind.Number or TokenKind.Identifier or TokenKind.Dot)
            {
                if (Peek(1).Kind is TokenKind.LBrace or TokenKind.Colon && Current.Kind == TokenKind.Identifier)
                    break;
                Advance();
            }
            Match(TokenKind.Semicolon);
        }

        private XElement? TryParseTemplate()
        {
            Advance(); // 'template'
            var (templateClass, _, _) = ParseTypeName();
            if (string.IsNullOrEmpty(templateClass))
            {
                RecoverToBraceClose();
                return null;
            }

            string? parentClass = null;
            if (Match(TokenKind.Colon))
            {
                var (resolvedParent, _, _) = ParseTypeName();
                parentClass = resolvedParent;
            }

            var template = new XElement("template", new XAttribute("class", templateClass));
            if (!string.IsNullOrEmpty(parentClass))
                template.SetAttributeValue("parent", parentClass);

            if (!Match(TokenKind.LBrace))
            {
                RecoverToBraceClose();
                return template;
            }

            ParseObjectBody(template, templateClass);
            Match(TokenKind.RBrace);
            return template;
        }

        private XElement? TryParseMenu()
        {
            Advance(); // 'menu'
            var menu = new XElement("menu");
            if (Current.Kind == TokenKind.Identifier)
                menu.SetAttributeValue("id", Advance().Text);

            if (!Match(TokenKind.LBrace))
                return menu;

            ParseMenuBody(menu);
            Match(TokenKind.RBrace);
            return menu;
        }

        private void ParseMenuBody(XElement parent)
        {
            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.RBrace)
            {
                if (Current.Kind == TokenKind.Identifier && Current.Text == "section")
                {
                    Advance();
                    var section = new XElement("section");
                    if (Current.Kind == TokenKind.Identifier)
                        section.SetAttributeValue("id", Advance().Text);
                    if (Match(TokenKind.LBrace))
                    {
                        ParseMenuBody(section);
                        Match(TokenKind.RBrace);
                    }
                    parent.Add(section);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "submenu")
                {
                    Advance();
                    var submenu = new XElement("submenu");
                    if (Current.Kind == TokenKind.Identifier)
                        submenu.SetAttributeValue("id", Advance().Text);
                    if (Match(TokenKind.LParen))
                    {
                        if (TryParseMenuStringValue(out var text, out var translatable, out var ctx, out var line))
                        {
                            var attr = new XElement("attribute", new XAttribute("name", "label"), text);
                            if (translatable)
                            {
                                attr.SetAttributeValue("translatable", "yes");
                                if (ctx is not null)
                                    attr.SetAttributeValue("context", ctx);
                                if (line > 0)
                                    attr.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                            }
                            submenu.Add(attr);
                        }
                        SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
                    }
                    if (Match(TokenKind.LBrace))
                    {
                        ParseMenuBody(submenu);
                        Match(TokenKind.RBrace);
                    }
                    parent.Add(submenu);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "item")
                {
                    Advance();
                    var item = new XElement("item");
                    if (Match(TokenKind.LParen))
                    {
                        var argIndex = 0;
                        while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.RParen)
                        {
                            if (TryParseMenuStringValue(out var val, out var translatable, out var ctx, out var line))
                            {
                                var attrName = argIndex == 0 ? "label" : argIndex == 1 ? "action" : argIndex == 2 ? "icon" : null;
                                if (attrName is not null)
                                {
                                    var attr = new XElement("attribute", new XAttribute("name", attrName), val);
                                    if (translatable)
                                    {
                                        attr.SetAttributeValue("translatable", "yes");
                                        if (ctx is not null)
                                            attr.SetAttributeValue("context", ctx);
                                        if (line > 0)
                                            attr.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                                    }
                                    item.Add(attr);
                                }
                            }
                            else
                            {
                                while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.Comma && Current.Kind != TokenKind.RParen)
                                    Advance();
                            }
                            argIndex++;
                            if (!Match(TokenKind.Comma))
                                break;
                        }
                        Match(TokenKind.RParen);
                        Match(TokenKind.Semicolon);
                    }
                    else if (Match(TokenKind.LBrace))
                    {
                        ParseMenuBody(item);
                        Match(TokenKind.RBrace);
                    }
                    parent.Add(item);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
                {
                    var attrName = Advance().Text;
                    Advance(); // ':'
                    if (TryParseMenuStringValue(out var val, out var translatable, out var ctx, out var line))
                    {
                        var attr = new XElement("attribute", new XAttribute("name", attrName), val);
                        if (translatable)
                        {
                            attr.SetAttributeValue("translatable", "yes");
                            if (ctx is not null)
                                attr.SetAttributeValue("context", ctx);
                            if (line > 0)
                                attr.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                        }
                        parent.Add(attr);
                        Match(TokenKind.Semicolon);
                    }
                    else
                    {
                        RecoverToSemicolonOrBrace();
                    }
                    continue;
                }
                if (Current.Kind == TokenKind.Semicolon)
                {
                    Advance();
                    continue;
                }
                Advance();
            }
        }

        private bool TryParseMenuStringValue(out string text, out bool translatable, out string? context, out int line)
        {
            text = "";
            translatable = false;
            context = null;
            line = 0;

            if (Current.Kind == TokenKind.Identifier && Current.Text == "_" && Peek(1).Kind == TokenKind.LParen)
            {
                Advance(); // '_'
                Advance(); // '('
                if (Current.Kind == TokenKind.String)
                {
                    (text, line) = ParseStringConcat();
                    translatable = true;
                }
                SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
                return translatable;
            }
            if (Current.Kind == TokenKind.Identifier && Current.Text == "C_" && Peek(1).Kind == TokenKind.LParen)
            {
                Advance(); // 'C_'
                Advance(); // '('
                if (Current.Kind == TokenKind.String)
                    (context, _) = ParseStringConcat();
                Match(TokenKind.Comma);
                if (Current.Kind == TokenKind.String)
                {
                    (text, line) = ParseStringConcat();
                    translatable = true;
                }
                SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
                return translatable;
            }
            if (Current.Kind == TokenKind.String)
            {
                (text, line) = ParseStringConcat();
                return true;
            }
            return false;
        }

        private XElement? TryParseObject(string? templateClass)
        {
            var (nativeClass, managedType, _) = ParseTypeName();
            if (string.IsNullOrEmpty(nativeClass))
            {
                RecoverToSemicolonOrBrace();
                return null;
            }

            var obj = new XElement("object", new XAttribute("class", nativeClass));
            if (managedType is not null)
                obj.SetAttributeValue("giral-managed", managedType);

            if (Current.Kind == TokenKind.Identifier)
                obj.SetAttributeValue("id", Advance().Text);

            if (!Match(TokenKind.LBrace))
            {
                RecoverToSemicolonOrBrace();
                return obj;
            }

            ParseObjectBody(obj, templateClass);
            Match(TokenKind.RBrace);
            return obj;
        }

        private void ParseObjectBody(XElement owner, string? templateClass)
        {
            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.RBrace)
            {
                // Child with [annotation]
                if (Current.Kind == TokenKind.LBracket)
                {
                    var childType = ParseChildAnnotation();
                    if (LooksLikeObjectStart())
                    {
                        if (TryParseObject(templateClass) is { } childObj)
                        {
                            var childEl = new XElement("child", childObj);
                            if (childType is not null)
                                childEl.SetAttributeValue("type", childType);
                            owner.Add(childEl);
                        }
                    }
                    continue;
                }

                // Signal with detail: signal::detail => ...
                if (Current.Kind == TokenKind.Identifier &&
                    Peek(1).Kind == TokenKind.DoubleColon &&
                    Peek(2).Kind == TokenKind.Identifier &&
                    Peek(3).Kind == TokenKind.Arrow)
                {
                    var sigName = Advance().Text;
                    Advance(); // '::'
                    var detail = Advance().Text;
                    Advance(); // '=>'
                    ParseSignal(owner, sigName + "::" + detail);
                    continue;
                }

                // Signal: clicked => ...
                if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Arrow)
                {
                    var sigName = Advance().Text;
                    Advance(); // '=>'
                    ParseSignal(owner, sigName);
                    continue;
                }

                // Property assignment: prop-name: ...
                if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
                {
                    var propName = Advance().Text;
                    Advance(); // ':'
                    ParsePropertyAssignment(owner, propName, templateClass);
                    continue;
                }

                // Nested child object
                if (LooksLikeObjectStart())
                {
                    if (TryParseObject(templateClass) is { } childObj)
                        owner.Add(new XElement("child", childObj));
                    continue;
                }

                // Extension blocks like styles [...], items [...], accessibility { ... }, layout { ... }
                if (Current.Kind == TokenKind.Identifier && Peek(1).Kind is TokenKind.LBracket or TokenKind.LBrace)
                {
                    Advance();
                    if (Current.Kind == TokenKind.LBracket)
                        ScanBlockForTranslatableStrings(owner, TokenKind.LBracket, TokenKind.RBracket);
                    else if (Current.Kind == TokenKind.LBrace)
                        ScanBlockForTranslatableStrings(owner, TokenKind.LBrace, TokenKind.RBrace);
                    continue;
                }

                if (Current.Kind == TokenKind.Semicolon)
                {
                    Advance();
                    continue;
                }

                // Mid-edit resilience: advance cleanly past unrecognized tokens on current statement
                if (Current.Kind == TokenKind.Identifier &&
                    Peek(1).Kind is not (TokenKind.RBrace or TokenKind.Colon or TokenKind.Arrow or TokenKind.DoubleColon))
                {
                    Advance();
                    continue;
                }

                Advance();
            }
        }

        private string? ParseChildAnnotation()
        {
            Advance(); // '['
            string? childType = null;
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.RBracket)
            {
                childType = Advance().Text;
            }
            else if (Current.Kind == TokenKind.Identifier && Current.Text == "type" && Peek(1).Kind == TokenKind.Equals)
            {
                Advance(); // 'type'
                Advance(); // '='
                if (Current.Kind is TokenKind.String or TokenKind.Identifier)
                    childType = Current.Kind == TokenKind.String ? ParseStringConcat().Text : Advance().Text;
            }
            SkipBalanced(TokenKind.LBracket, TokenKind.RBracket, alreadyInside: true);
            return childType;
        }

        private void ParseSignal(XElement owner, string signalName)
        {
            Match(TokenKind.Dollar);
            var handler = Current.Kind == TokenKind.Identifier ? Advance().Text : "";
            string? peerObject = null;
            if (Match(TokenKind.LParen))
            {
                if (Current.Kind == TokenKind.Identifier)
                    peerObject = Advance().Text;
                SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
            }

            var after = false;
            bool? swapped = null;
            while (Current.Kind == TokenKind.Identifier)
            {
                if (Current.Text == "after")
                {
                    after = true;
                    Advance();
                }
                else if (Current.Text == "swapped")
                {
                    swapped = true;
                    Advance();
                }
                else if (Current.Text == "not-swapped")
                {
                    swapped = false;
                    Advance();
                }
                else
                {
                    break;
                }
            }
            Match(TokenKind.Semicolon);

            if (string.IsNullOrEmpty(handler))
                return;

            var signal = new XElement(
                "signal",
                new XAttribute("name", signalName),
                new XAttribute("handler", handler));
            if (swapped.HasValue)
                signal.SetAttributeValue("swapped", swapped.Value ? "True" : "False");
            if (after)
                signal.SetAttributeValue("after", "True");
            if (peerObject is not null)
                signal.SetAttributeValue("object", peerObject);
            owner.Add(signal);
        }

        private void ParsePropertyAssignment(XElement owner, string propName, string? templateClass)
        {
            if (LooksLikeObjectStart())
            {
                if (TryParseObject(templateClass) is { } inlineObj)
                    owner.Add(new XElement("property", new XAttribute("name", propName), inlineObj));
                Match(TokenKind.Semicolon);
                return;
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "bind")
            {
                Advance();
                ParseBindingProperty(owner, propName, templateClass);
                return;
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "expr")
            {
                Advance();
                ParseBindingProperty(owner, propName, templateClass);
                return;
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "_" && Peek(1).Kind == TokenKind.LParen)
            {
                Advance(); // '_'
                Advance(); // '('
                if (Current.Kind == TokenKind.String)
                {
                    var (key, line) = ParseStringConcat();
                    var prop = new XElement("property", new XAttribute("name", propName), key);
                    prop.SetAttributeValue("translatable", "yes");
                    if (line > 0)
                        prop.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                    owner.Add(prop);
                }
                SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
                Match(TokenKind.Semicolon);
                return;
            }

            if (Current.Kind == TokenKind.Identifier && Current.Text == "C_" && Peek(1).Kind == TokenKind.LParen)
            {
                Advance(); // 'C_'
                Advance(); // '('
                string? ctx = null;
                if (Current.Kind == TokenKind.String)
                    (ctx, _) = ParseStringConcat();
                Match(TokenKind.Comma);
                if (Current.Kind == TokenKind.String)
                {
                    var (key, line) = ParseStringConcat();
                    var prop = new XElement("property", new XAttribute("name", propName), key);
                    prop.SetAttributeValue("translatable", "yes");
                    if (ctx is not null)
                        prop.SetAttributeValue("context", ctx);
                    if (line > 0)
                        prop.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                    owner.Add(prop);
                }
                SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
                Match(TokenKind.Semicolon);
                return;
            }

            if (Current.Kind == TokenKind.String)
            {
                var (val, _) = ParseStringConcat();
                owner.Add(new XElement("property", new XAttribute("name", propName), val));
                if (Current.Kind == TokenKind.Semicolon)
                {
                    Advance();
                    return;
                }
                // Fall through if expression continues
            }
            else if (Current.Kind is TokenKind.Identifier or TokenKind.Number && Peek(1).Kind == TokenKind.Semicolon)
            {
                var scalar = Advance().Text;
                Advance(); // ';'
                owner.Add(new XElement("property", new XAttribute("name", propName), scalar));
                return;
            }

            // Complex value / flags / list: scan for nested _() / C_() up to ';' or '}'
            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.Semicolon && Current.Kind != TokenKind.RBrace)
            {
                if (Current.Kind == TokenKind.Identifier && Current.Text == "_" && Peek(1).Kind == TokenKind.LParen)
                {
                    EmitNestedTranslatableItem(owner, hasContext: false);
                    continue;
                }
                if (Current.Kind == TokenKind.Identifier && Current.Text == "C_" && Peek(1).Kind == TokenKind.LParen)
                {
                    EmitNestedTranslatableItem(owner, hasContext: true);
                    continue;
                }
                if (Current.Kind == TokenKind.LBracket)
                {
                    ScanBlockForTranslatableStrings(owner, TokenKind.LBracket, TokenKind.RBracket);
                    continue;
                }
                if (Current.Kind == TokenKind.LBrace)
                {
                    ScanBlockForTranslatableStrings(owner, TokenKind.LBrace, TokenKind.RBrace);
                    continue;
                }
                if (Current.Kind == TokenKind.LParen)
                {
                    ScanBlockForTranslatableStrings(owner, TokenKind.LParen, TokenKind.RParen);
                    continue;
                }
                Advance();
            }
            Match(TokenKind.Semicolon);
        }

        private void ParseBindingProperty(XElement owner, string propName, string? templateClass)
        {
            if (Current.Kind == TokenKind.Dollar)
            {
                Advance(); // '$'
                var funcName = Current.Kind == TokenKind.Identifier ? Advance().Text : "";
                var args = new List<XElement>();
                if (Match(TokenKind.LParen))
                {
                    while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.RParen)
                    {
                        if (ParseClosureArg(templateClass) is { } argEl)
                            args.Add(argEl);
                        if (!Match(TokenKind.Comma))
                        {
                            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.Comma && Current.Kind != TokenKind.RParen)
                                Advance();
                            if (!Match(TokenKind.Comma))
                                break;
                        }
                    }
                    Match(TokenKind.RParen);
                }

                string? girType = null;
                if (Current.Kind == TokenKind.Identifier && Current.Text == "as")
                {
                    Advance();
                    if (Match(TokenKind.LAngle))
                    {
                        var typeTok = Current.Kind == TokenKind.Identifier ? Advance().Text : "";
                        girType = MapClosureReturnType(typeTok);
                        Match(TokenKind.RAngle);
                    }
                }

                RecoverToSemicolonOrBrace();

                if (!string.IsNullOrEmpty(funcName))
                {
                    var closure = new XElement("closure", new XAttribute("function", funcName));
                    if (girType is not null)
                        closure.SetAttributeValue("type", girType);
                    foreach (var a in args)
                        closure.Add(a);
                    owner.Add(new XElement("binding", new XAttribute("name", propName), closure));
                }
                return;
            }

            // Simple bind source.prop [flags];
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Dot && Peek(2).Kind == TokenKind.Identifier)
            {
                var sourceId = Advance().Text;
                Advance(); // '.'
                var sourceProp = Advance().Text;
                var prop = new XElement("property",
                    new XAttribute("name", propName),
                    new XAttribute("bind-source", sourceId == "template" && templateClass is not null ? templateClass : sourceId),
                    new XAttribute("bind-property", sourceProp));
                owner.Add(prop);
            }

            RecoverToSemicolonOrBrace();
        }

        private XElement? ParseClosureArg(string? templateClass)
        {
            if (Current.Kind == TokenKind.String)
            {
                var (val, _) = ParseStringConcat();
                return new XElement("constant", new XAttribute("type", "gchararray"), val);
            }
            if (Current.Kind == TokenKind.Number)
            {
                var num = Advance().Text;
                var type = num.IndexOf('.') >= 0 ? "gdouble" : "gint";
                return new XElement("constant", new XAttribute("type", type), num);
            }
            if (Current.Kind == TokenKind.Identifier && Current.Text is "true" or "false")
            {
                var b = Advance().Text;
                return new XElement("constant", new XAttribute("type", "gboolean"), b);
            }
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Dot && Peek(2).Kind == TokenKind.Identifier)
            {
                var target = Advance().Text;
                Advance(); // '.'
                var prop = Advance().Text;
                var resolvedTarget = target == "template" && templateClass is not null ? templateClass : target;
                return new XElement("lookup", new XAttribute("name", prop), resolvedTarget);
            }
            return null;
        }

        private void ScanBlockForTranslatableStrings(XElement owner, TokenKind openKind, TokenKind closeKind)
        {
            if (!Match(openKind))
                return;
            var depth = 1;
            while (Current.Kind != TokenKind.Eof && depth > 0)
            {
                if (Current.Kind == openKind)
                {
                    depth++;
                    Advance();
                }
                else if (Current.Kind == closeKind)
                {
                    depth--;
                    Advance();
                }
                else if (Current.Kind == TokenKind.Identifier && Current.Text == "_" && Peek(1).Kind == TokenKind.LParen)
                {
                    EmitNestedTranslatableItem(owner, hasContext: false);
                }
                else if (Current.Kind == TokenKind.Identifier && Current.Text == "C_" && Peek(1).Kind == TokenKind.LParen)
                {
                    EmitNestedTranslatableItem(owner, hasContext: true);
                }
                else
                {
                    Advance();
                }
            }
        }

        private void EmitNestedTranslatableItem(XElement owner, bool hasContext)
        {
            Advance(); // '_' or 'C_'
            Advance(); // '('
            string? ctx = null;
            if (hasContext)
            {
                if (Current.Kind == TokenKind.String)
                    (ctx, _) = ParseStringConcat();
                Match(TokenKind.Comma);
            }
            if (Current.Kind == TokenKind.String)
            {
                var (key, line) = ParseStringConcat();
                var item = new XElement("item", key);
                item.SetAttributeValue("translatable", "yes");
                if (ctx is not null)
                    item.SetAttributeValue("context", ctx);
                if (line > 0)
                    item.SetAttributeValue("giral-line", line.ToString(CultureInfo.InvariantCulture));
                owner.Add(item);
            }
            SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: true);
        }

        private bool LooksLikeObjectStart()
        {
            if (Current.Kind == TokenKind.Dollar && Peek(1).Kind == TokenKind.Identifier)
                return true;
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Dot && Peek(2).Kind == TokenKind.Identifier)
                return Peek(3).Kind == TokenKind.LBrace || (Peek(3).Kind == TokenKind.Identifier && Peek(4).Kind == TokenKind.LBrace);
            if (Current.Kind == TokenKind.Identifier && Current.Text.Length > 0 && char.IsUpper(Current.Text[0]))
                return Peek(1).Kind == TokenKind.LBrace || (Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.LBrace);
            return false;
        }

        private (string NativeClass, string? ManagedType, NativeTypeEntry? NativeEntry) ParseTypeName()
        {
            if (Match(TokenKind.Dollar))
            {
                var sb = new StringBuilder();
                if (Current.Kind == TokenKind.Identifier)
                    sb.Append(Advance().Text);
                while (Match(TokenKind.Dot) && Current.Kind == TokenKind.Identifier)
                    sb.Append(Advance().Text);
                var raw = sb.ToString();
                if (raw.Length == 0)
                    return ("", null, null);
                if (nativeCatalog.TryGetByNativeType(raw, out var byNative))
                    return (byNative!.NativeType, byNative.ManagedType, byNative);
                return (raw, null, null);
            }

            if (Current.Kind != TokenKind.Identifier)
                return ("", null, null);

            var first = Advance().Text;
            if (Match(TokenKind.Dot) && Current.Kind == TokenKind.Identifier)
            {
                var second = Advance().Text;
                if (nativeCatalog.TryGetByBlueprintName(first, second, out var byQualified))
                    return (byQualified!.NativeType, byQualified.ManagedType, byQualified);
                return (first + second, null, null);
            }

            // Unqualified type name: try using namespaces against NativeTypeCatalog, then Compilation
            foreach (var ns in usingNamespaces)
            {
                if (nativeCatalog.TryGetByBlueprintName(ns, first, out var byUsing))
                    return (byUsing!.NativeType, byUsing.ManagedType, byUsing);
            }
            foreach (var ns in usingNamespaces)
            {
                if (compilation.GetTypeByMetadataName(ns + "." + first) is not null)
                    return (ns + first, null, null);
            }
            foreach (var ns in DefaultNativeLookupNamespaces)
            {
                if (compilation.GetTypeByMetadataName(ns + "." + first) is not null)
                    return (ns + first, null, null);
            }

            var fallbackNs = usingNamespaces.FirstOrDefault() ?? "Gtk";
            return (fallbackNs + first, null, null);
        }

        private (string Text, int Line) ParseStringConcat()
        {
            var first = Advance();
            var line = first.Line;
            if (Current.Kind != TokenKind.String)
                return (first.Text, line);

            var sb = new StringBuilder(first.Text);
            while (Current.Kind == TokenKind.String)
                sb.Append(Advance().Text);
            return (sb.ToString(), line);
        }

        private void SkipBalanced(TokenKind openKind, TokenKind closeKind, bool alreadyInside)
        {
            var depth = alreadyInside ? 1 : 0;
            if (!alreadyInside)
            {
                if (!Match(openKind))
                    return;
                depth = 1;
            }
            while (Current.Kind != TokenKind.Eof && depth > 0)
            {
                if (Current.Kind == openKind)
                    depth++;
                else if (Current.Kind == closeKind)
                    depth--;
                Advance();
            }
        }

        private void RecoverToSemicolonOrBrace()
        {
            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.Semicolon && Current.Kind != TokenKind.RBrace)
            {
                if (Current.Kind == TokenKind.LBrace)
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace, alreadyInside: false);
                else if (Current.Kind == TokenKind.LParen)
                    SkipBalanced(TokenKind.LParen, TokenKind.RParen, alreadyInside: false);
                else if (Current.Kind == TokenKind.LBracket)
                    SkipBalanced(TokenKind.LBracket, TokenKind.RBracket, alreadyInside: false);
                else
                    Advance();
            }
            Match(TokenKind.Semicolon);
        }

        private void RecoverToBraceClose()
        {
            while (Current.Kind != TokenKind.Eof && Current.Kind != TokenKind.RBrace)
            {
                if (Current.Kind == TokenKind.LBrace)
                {
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace, alreadyInside: false);
                    return;
                }
                Advance();
            }
        }

        private static string MapClosureReturnType(string raw) => raw switch
        {
            "string" or "gchararray" or "utf8" => "gchararray",
            "bool" or "gboolean" => "gboolean",
            "int" or "gint" => "gint",
            "uint" or "guint" => "guint",
            "double" or "gdouble" => "gdouble",
            _ => raw
        };

        private static void AssignSyntheticIds(XElement iface)
        {
            var used = new HashSet<string>(
                iface.DescendantsAndSelf().Attributes("id").Select(a => a.Value),
                StringComparer.Ordinal);
            var index = 0;
            foreach (var element in iface.Descendants("object"))
            {
                var hasActionTarget = element.Elements("property").Any(p => (string?)p.Attribute("name") == "action-name") &&
                                      element.Elements("property").Any(p => (string?)p.Attribute("name") == "action-target");
                if (element.Attribute("id") is not null ||
                    (element.Parent != iface && element.Element("signal") is null && element.Attribute("giral-managed") is null && !hasActionTarget))
                {
                    continue;
                }

                string id;
                do id = "__giral_" + index++.ToString(CultureInfo.InvariantCulture); while (!used.Add(id));
                element.SetAttributeValue("id", id);
            }
        }
    }
}
