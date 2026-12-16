using System;
using System.Collections.Generic;
using System.Globalization;

// The pinned SharedShader constructor reads Haxe-serialized ShaderData. Decode the actual
// program passed by the DLL, preserving object references as haxe.Unserializer does.
internal sealed class MobVertexProgram
{
    private readonly string source;
    private readonly List<object> objects = new();
    private readonly List<string> strings = new();
    private int at;

    private MobVertexProgram(string source) => this.source = source;
    private sealed record Tag(string Name, int Index, object[] Args);
    private char Take() => source[at++];
    private void Expect(char c) { if (Take() != c) throw new FormatException("expected " + c); }
    private int Integer()
    {
        var start = at;
        if (source[at] == '-') at++;
        while (at < source.Length && char.IsAsciiDigit(source[at])) at++;
        return int.Parse(source.AsSpan(start, at - start), CultureInfo.InvariantCulture);
    }

    private object Read()
    {
        switch (Take())
        {
            case 'z': return 0;
            case 'i': return Integer();
            case 'r': return objects[Integer()];
            case 'R': return strings[Integer()];
            case 'y':
                int length = Integer(); Expect(':');
                string value = Uri.UnescapeDataString(source.Substring(at, length));
                at += length; strings.Add(value); return value;
            case 'a':
                var array = new List<object>(); objects.Add(array);
                while (source[at] != 'h') array.Add(Read());
                at++; return array;
            case 'o':
                var obj = new Dictionary<string, object>(); objects.Add(obj);
                while (source[at] != 'g') { var key = (string)Read(); obj.Add(key, Read()); }
                at++; return obj;
            case 'j':
                var name = (string)Read(); Expect(':'); int index = Integer(); Expect(':');
                var args = new object[Integer()];
                for (int i = 0; i < args.Length; i++) args[i] = Read();
                var tag = new Tag(name,index,args); objects.Add(tag); return tag;
            default: throw new FormatException("unexpected shader token at " + (at - 1));
        }
    }

    private static object Field(object obj, string key) => ((Dictionary<string,object>)obj)[key];
    private static object[] EnumArgs(object value, string name, int index, int count) =>
        value is Tag t && t.Name == name && t.Index == index && t.Args.Length == count
            ? t.Args : throw new FormatException("expected " + name + " constructor " + index);
    private static object[] Expr(object e, int index, int count) =>
        EnumArgs(Field(e,"e"),"hxsl.TExprDef",index,count);
    private static void Variable(object v, string name, int kind)
    {
        if (!Equals(Field(v,"name"),name)) throw new FormatException("expected variable " + name);
        EnumArgs(Field(v,"kind"),"hxsl.VarKind",kind,0);
        var type = EnumArgs(Field(v,"type"),"hxsl.Type",5,2);
        if (!Equals(type[0],4)) throw new FormatException("expected Vec4");
        EnumArgs(type[1],"hxsl.VecType",1,0);
    }

    internal static void Verify(string text)
    {
        var decoder = new MobVertexProgram(text);
        var data = decoder.Read();
        var vars = (List<object>)Field(data,"vars");
        var funs = (List<object>)Field(data,"funs");
        if (decoder.at != text.Length || vars.Count != 3 || funs.Count != 1)
            throw new FormatException("unexpected shader inputs or code");
        Variable(vars[0],"mobDrawOffset",2);
        Variable(vars[1],"absolutePosition",4);
        if (!ReferenceEquals(Field(funs[0],"ref"),vars[2]) || !Equals(Field(vars[2],"name"),"__init__vertex"))
            throw new FormatException("expected the vertex initialiser");
        EnumArgs(Field(funs[0],"kind"),"hxsl.FunctionKind",2,0);
        var block = (List<object>)Expr(Field(funs[0],"expr"),4,1)[0];
        if (block.Count != 1) throw new FormatException("expected one vertex assignment");
        var set = Expr(block[0],5,3);
        var add = Expr(set[2],5,3);
        EnumArgs(set[0],"haxe.macro.Binop",4,0); // OpAssign
        EnumArgs(add[0],"haxe.macro.Binop",0,0); // OpAdd
        if (!ReferenceEquals(Expr(set[1],1,1)[0],vars[1]) ||
            !ReferenceEquals(Expr(add[1],1,1)[0],vars[1]) ||
            !ReferenceEquals(Expr(add[2],1,1)[0],vars[0]))
            throw new FormatException("vertex assignment must add parameter zero to absolutePosition");
    }
}
