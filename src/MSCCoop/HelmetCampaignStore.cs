using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MSCCoop.Net;

namespace MSCCoop;

struct HelmetCampaignRecord
{
    public HelmetId Id;
    public Vec3 Position;
    public Quat Rotation;
    // Current wearer at this checkpoint, never an exclusive physical-item owner.
    public string Wearer;
}
sealed class HelmetCampaignStore(string directory)
{
    const uint Magic=0x314d4c48;
    const int MaxBytes=1024;
    public HelmetCampaignRecord[] Load(string world)
    {
        if(!PlayerLocationStore.ValidKey(world))throw new IOException("Неизвестный мир шлемов");
        string path=Path.Combine(directory,world+".helmets");if(!File.Exists(path))return null;
        if(new FileInfo(path).Length>MaxBytes)throw new IOException("Слишком большой файл шлемов");
        return Decode(File.ReadAllBytes(path),world);
    }
    public void Save(string world,HelmetCampaignRecord[] values)
    {
        byte[] bytes=Encode(world,values);Directory.CreateDirectory(directory);
        string path=Path.Combine(directory,world+".helmets"),temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temporary,bytes);
            if(File.Exists(path))File.Replace(temporary,path,path+".bak");else File.Move(temporary,path);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
    static bool Valid(HelmetCampaignRecord value)
    {
        var p=value.Position;var q=value.Rotation;float length=q.X*q.X+q.Y*q.Y+q.Z*q.Z+q.W*q.W;
        return HelmetCatalogue.ValidId(value.Id)&&value.Wearer!=null&&(value.Wearer.Length==0||PlayerLocationStore.ValidIdentity(value.Wearer))&&
            Finite(p.X)&&Finite(p.Y)&&Finite(p.Z)&&Math.Abs(p.X)<=5000&&Math.Abs(p.Z)<=5000&&p.Y>=-100&&p.Y<=1000&&
            Finite(length)&&length>.5f&&length<1.5f;
    }
    public static byte[] Encode(string world,HelmetCampaignRecord[] values)
    {
        if(!PlayerLocationStore.ValidKey(world)||values==null||values.Length!=HelmetCatalogue.Count)throw new IOException("Неполный набор шлемов");
        byte[] payload;
        using(var stream=new MemoryStream())using(var writer=new BinaryWriter(stream))
        {
            writer.Write(Magic);writer.Write((byte)1);writer.Write(Encoding.ASCII.GetBytes(world));writer.Write((byte)HelmetCatalogue.Count);
            var wearers=new HashSet<string>();
            for(int i=0;i<values.Length;i++)
            {
                var v=values[i];if(!Valid(v)||v.Id!=(HelmetId)(i+1)||v.Wearer.Length!=0&&!wearers.Add(v.Wearer))throw new IOException("Повтор ID/носящего или неверная поза шлема");
                writer.Write((byte)v.Id);writer.Write(v.Position.X);writer.Write(v.Position.Y);writer.Write(v.Position.Z);
                writer.Write(v.Rotation.X);writer.Write(v.Rotation.Y);writer.Write(v.Rotation.Z);writer.Write(v.Rotation.W);
                byte[] identity=Encoding.ASCII.GetBytes(v.Wearer);writer.Write((byte)identity.Length);writer.Write(identity);
            }
            payload=stream.ToArray();
        }
        using(var sha=SHA256.Create())
        {
            var hash=sha.ComputeHash(payload);var result=new byte[payload.Length+hash.Length];
            Buffer.BlockCopy(payload,0,result,0,payload.Length);Buffer.BlockCopy(hash,0,result,payload.Length,hash.Length);return result;
        }
    }
    public static HelmetCampaignRecord[] Decode(byte[] bytes,string world)
    {
        if(!PlayerLocationStore.ValidKey(world)||bytes==null||bytes.Length<32||bytes.Length>MaxBytes)throw new IOException("Неверный файл шлемов");
        int length=bytes.Length-32;
        using(var sha=SHA256.Create())
        {var hash=sha.ComputeHash(bytes,0,length);for(int i=0;i<hash.Length;i++)if(hash[i]!=bytes[length+i])throw new IOException("Контрольная сумма шлемов не совпала");}
        try
        {
            using(var stream=new MemoryStream(bytes,0,length,false))using(var reader=new BinaryReader(stream))
            {
                if(reader.ReadUInt32()!=Magic||reader.ReadByte()!=1||Encoding.ASCII.GetString(reader.ReadBytes(64))!=world||reader.ReadByte()!=HelmetCatalogue.Count)
                    throw new IOException("Шлемы принадлежат другому миру/формату");
                var result=new HelmetCampaignRecord[HelmetCatalogue.Count];var wearers=new HashSet<string>();
                for(int i=0;i<result.Length;i++)
                {
                    var value=new HelmetCampaignRecord{Id=(HelmetId)reader.ReadByte(),Position=new Vec3{X=reader.ReadSingle(),Y=reader.ReadSingle(),Z=reader.ReadSingle()},
                        Rotation=new Quat{X=reader.ReadSingle(),Y=reader.ReadSingle(),Z=reader.ReadSingle(),W=reader.ReadSingle()}};
                    int n=reader.ReadByte();if(n>36)throw new IOException("Слишком длинный профиль шлема");
                    var identity=reader.ReadBytes(n);if(identity.Length!=n)throw new EndOfStreamException();
                    foreach(var b in identity)if(b>127)throw new IOException("Неверный профиль шлема");
                    value.Wearer=Encoding.ASCII.GetString(identity);
                    if(!Valid(value)||value.Id!=(HelmetId)(i+1)||value.Wearer.Length!=0&&!wearers.Add(value.Wearer))throw new IOException("Повтор ID/носящего или неверная поза шлема");
                    result[i]=value;
                }
                if(stream.Position!=length)throw new IOException("Лишние данные в файле шлемов");return result;
            }
        }
        catch(EndOfStreamException){throw new IOException("Неполный файл шлемов");}
    }
}
