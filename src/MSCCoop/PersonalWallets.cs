using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
namespace MSCCoop;
sealed class PersonalWallets
{
 public const float StartingMoney=3000, Maximum=100000000, Minimum=-1000000;
 readonly float[] balances; readonly uint[] sequences,revisions; readonly bool[] ready;
 public PersonalWallets(int n){balances=new float[n];sequences=new uint[n];revisions=new uint[n];ready=new bool[n];}
 public bool Ready(byte a)=>a<ready.Length&&ready[a];
 public float Balance(byte a)=>Ready(a)?balances[a]:0;
 public uint Sequence(byte a)=>Ready(a)?sequences[a]:0;
 public uint Revision(byte a)=>Ready(a)?revisions[a]:0;
 public static bool Valid(float n)=>!float.IsNaN(n)&&!float.IsInfinity(n)&&n>=Minimum&&n<=Maximum;
 public bool Initialize(byte a,float n){if(a>=ready.Length||!Valid(n))return false;balances[a]=n;sequences[a]=0;revisions[a]=1;ready[a]=true;return true;}
 public bool Observe(byte a,float n){if(!Ready(a)||!Valid(n))return false;if(balances[a]==n)return true;if(revisions[a]==uint.MaxValue)return false;balances[a]=n;revisions[a]++;return true;}
 public bool Delta(byte a,uint seq,float n){if(!Ready(a)||seq==0||!Valid(n))return false;if(seq<=sequences[a])return true;if(seq!=sequences[a]+1||!Valid(balances[a]+n)||revisions[a]==uint.MaxValue)return false;balances[a]+=n;sequences[a]=seq;revisions[a]++;return true;}
 public bool TryDebit(byte a,float amount,float reserve=0){if(!Ready(a)||!Valid(amount)||!Valid(reserve)||amount<0||reserve<0||balances[a]<amount+reserve||!Valid(amount+reserve)||revisions[a]==uint.MaxValue)return false;return Observe(a,balances[a]-amount);}
 public bool Credit(byte a,float n)=>Ready(a)&&Valid(n)&&Observe(a,balances[a]+n);
 public bool CreditPair(byte a,float x,byte b,float y){if(a==b||!Ready(a)||!Ready(b)||!Valid(x)||!Valid(y)||x<0||y<0||!Valid(balances[a]+x)||!Valid(balances[b]+y)||revisions[a]==uint.MaxValue||revisions[b]==uint.MaxValue)return false;balances[a]+=x;balances[b]+=y;revisions[a]++;revisions[b]++;return true;}
 public bool Escrow(byte a,byte b,float n){if(a==b||!Ready(a)||!Ready(b)||!Valid(n)||n<=0||balances[a]<n||balances[b]<n||revisions[a]==uint.MaxValue||revisions[b]==uint.MaxValue)return false;balances[a]-=n;balances[b]-=n;revisions[a]++;revisions[b]++;return true;}
}
sealed class WalletFileStore(string directory)
{
 const int MaxProfiles=256; static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
 public static bool ValidIdentity(string key){if(string.IsNullOrEmpty(key)||key.Length>72)return false;bool lan=key.StartsWith("lan:",StringComparison.Ordinal),steam=key.StartsWith("steam:",StringComparison.Ordinal);int start=lan?4:steam?6:-1;if(start<0||(lan&&key.Length!=36)||(steam&&(key.Length<=6||key.Length>26)))return false;for(int i=start;i<key.Length;i++)if(!(key[i]>='0'&&key[i]<='9')&&!(lan&&key[i]>='a'&&key[i]<='f'))return false;return true;}
 static bool ValidWorld(string key){if(key==null||key.Length!=64)return false;foreach(char c in key)if(!(c>='0'&&c<='9')&&!(c>='a'&&c<='f'))return false;return true;}
 string FileName(string world){if(!ValidWorld(world))throw new ArgumentException("Invalid wallet world key");return Path.Combine(directory,world+".txt");}
 public Dictionary<string,float> Load(string world){var result=new Dictionary<string,float>(StringComparer.Ordinal);string file=FileName(world);if(!File.Exists(file))return result;if(new FileInfo(file).Length>40000)throw new IOException("Wallet file too large");var lines=File.ReadAllLines(file);if(lines.Length==0||lines[0]!="SATCOOP_WALLETS_1"||lines.Length>MaxProfiles+1)throw new IOException("Invalid wallet header/count");for(int i=1;i<lines.Length;i++){var pair=lines[i].Split('\t');float n;if(pair.Length!=2||!ValidIdentity(pair[0])||!float.TryParse(pair[1],NumberStyles.Float,Inv,out n)||!PersonalWallets.Valid(n)||result.ContainsKey(pair[0]))throw new IOException("Invalid wallet record");result.Add(pair[0],n);}return result;}
 public void Save(string world,Dictionary<string,float> values){if(values.Count>MaxProfiles)throw new IOException("Too many wallet records");string file=FileName(world);var keys=new List<string>(values.Keys);keys.Sort(StringComparer.Ordinal);var lines=new List<string>{"SATCOOP_WALLETS_1"};foreach(string key in keys){if(!ValidIdentity(key)||!PersonalWallets.Valid(values[key]))throw new IOException("Invalid wallet record");lines.Add(key+"\t"+values[key].ToString("R",Inv));}Directory.CreateDirectory(directory);string temp=file+".tmp-"+Guid.NewGuid().ToString("N");File.WriteAllLines(temp,lines.ToArray());if(File.Exists(file))File.Replace(temp,file,null);else File.Move(temp,file);}
}
