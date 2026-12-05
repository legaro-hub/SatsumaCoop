using System;
using System.Collections.Generic;
using System.Globalization;
namespace MSCCoop.Net;

// A plan is inert data. It grants no admission and never edits a live object.
public struct BootstrapObjectIdentity
{
    public string Key,RootKey,ParentKey,ChildPath,PersistentId,TemplateIdentity;
    public uint Hash,BirthToken;
}
public struct BootstrapBirthChild
{
    public string Path,ParentPath;
}
public struct BootstrapBirthManifest
{
    public string RootKey,PersistentId,TemplateIdentity;
    public uint BirthToken;
    public BootstrapBirthChild[] Children;
}
public enum BootstrapIdentityFailureCode
{
    None,InvalidInput,Limit,InvalidKey,InvalidHash,DuplicateKey,HashCollision,DuplicateNativeIdentity,
    ParentInconsistent,InvalidBirth,MissingBirth,MissingTemplate,DuplicateTemplate,IdentityConflict,MissingStatic,UnknownStatic
}
public struct BootstrapIdentityFailure
{
    public BootstrapIdentityFailureCode Code;
    public string Key,Reason;
}
public enum BootstrapIdentityMappingKind { Exact,PersistentAlias,Recreated }
public struct BootstrapIdentityMapping
{
    public string HostKey,ClientKey;public uint HostHash,ClientHash;public BootstrapIdentityMappingKind Kind;
}
public struct BootstrapIdentityAdd
{
    public string RootKey;public BootstrapBirthManifest Manifest;public BootstrapObjectIdentity[] Objects;
}
public struct BootstrapIdentityRemove
{
    public string RootKey,Reason;public BootstrapObjectIdentity[] Objects;
}
public sealed class BootstrapIdentityPlan
{
    public readonly BootstrapIdentityMapping[] Mappings;
    public readonly BootstrapIdentityAdd[] Add;
    public readonly BootstrapIdentityRemove[] Remove;
    internal BootstrapIdentityPlan(List<BootstrapIdentityMapping> mappings,List<BootstrapIdentityAdd> add,List<BootstrapIdentityRemove> remove)
    {Mappings=mappings.ToArray();Add=add.ToArray();Remove=remove.ToArray();}
}
public static class BootstrapIdentityPlanner
{
    public const int MaxObjects=32768,MaxString=256;
    sealed class Catalog
    {
        public readonly Dictionary<string,BootstrapObjectIdentity> ByKey=new Dictionary<string,BootstrapObjectIdentity>(StringComparer.Ordinal);
        public readonly Dictionary<string,List<BootstrapObjectIdentity>> Groups=new Dictionary<string,List<BootstrapObjectIdentity>>(StringComparer.Ordinal);
        public readonly Dictionary<string,string> PersistentRoots=new Dictionary<string,string>(StringComparer.Ordinal);
    }
    public static bool TryPlan(BootstrapObjectIdentity[] host,BootstrapObjectIdentity[] joiner,BootstrapBirthManifest[] births,string[] availableTemplates,out BootstrapIdentityPlan plan,out BootstrapIdentityFailure failure)
    {
        plan=null;failure=default(BootstrapIdentityFailure);
        if(host==null||joiner==null||births==null||availableTemplates==null)return Fail(out failure,BootstrapIdentityFailureCode.InvalidInput,"","Catalog arrays must be present.");
        if(host.Length>MaxObjects||joiner.Length>MaxObjects||births.Length>MaxObjects||availableTemplates.Length>MaxObjects)return Fail(out failure,BootstrapIdentityFailureCode.Limit,"","Catalog limit exceeded.");
        Catalog authoritative,loaded;if(!ReadCatalog(host,out authoritative,out failure)||!ReadCatalog(joiner,out loaded,out failure))return false;
        // Both existing and canonical IDs coexist while an inert plan is reviewed.
        var allHashes=new Dictionary<uint,string>();foreach(var item in host)allHashes[item.Hash]=item.Key;
        foreach(var item in joiner)if(allHashes.TryGetValue(item.Hash,out var other)&&other!=item.Key)return Fail(out failure,BootstrapIdentityFailureCode.HashCollision,item.Key,"Different canonical and loaded keys share a network hash.");
        var templates=new HashSet<string>(StringComparer.Ordinal);foreach(var template in availableTemplates)
        {
            if(!Text(template,false))return Fail(out failure,BootstrapIdentityFailureCode.InvalidInput,"","Invalid template identity.");
            if(!templates.Add(template))return Fail(out failure,BootstrapIdentityFailureCode.DuplicateTemplate,template,"Template identity is ambiguous.");
        }
        var manifests=new Dictionary<string,BootstrapBirthManifest>(StringComparer.Ordinal);int childCount=0;
        foreach(var birth in births)
        {
            if(!Text(birth.RootKey,false)||!Text(birth.PersistentId,true)||!Text(birth.TemplateIdentity,false)||birth.Children==null||birth.Children.Length==0||birth.Children.Length>MaxObjects||childCount>MaxObjects-birth.Children.Length)return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,birth.RootKey,"Invalid or unbounded birth manifest.");
            childCount+=birth.Children.Length;
            if(manifests.ContainsKey(birth.RootKey))return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,birth.RootKey,"Duplicate birth root.");
            if(!authoritative.ByKey.TryGetValue(birth.RootKey,out var root)||root.RootKey!=root.Key||Kind(root.Key)=='s'||Kind(root.Key)=='l'||root.BirthToken!=birth.BirthToken||root.PersistentId!=birth.PersistentId||root.TemplateIdentity!=birth.TemplateIdentity)return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,birth.RootKey,"Birth does not describe the authoritative root.");
            if(!templates.Contains(birth.TemplateIdentity))return Fail(out failure,BootstrapIdentityFailureCode.MissingTemplate,birth.RootKey,"Exact birth template is unavailable.");
            var paths=new Dictionary<string,string>(StringComparer.Ordinal);foreach(var child in birth.Children)
            {
                if(!Path(child.Path,true)||!Path(child.ParentPath,true)||paths.ContainsKey(child.Path))return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,birth.RootKey,"Duplicate or malformed canonical birth child path.");
                paths.Add(child.Path,child.ParentPath);
            }
            if(!paths.TryGetValue("",out var rootParent)||rootParent!=""||paths.Count!=authoritative.Groups[birth.RootKey].Count)return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,birth.RootKey,"Birth must describe exactly one complete authoritative group.");
            foreach(var item in authoritative.Groups[birth.RootKey])
            {
                string expectedParent=item.ParentKey.Length==0?"":authoritative.ByKey[item.ParentKey].ChildPath;
                if(!paths.TryGetValue(item.ChildPath,out var parent)||parent!=expectedParent)return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,item.Key,"Birth child or canonical parent differs from catalog.");
            }
            manifests.Add(birth.RootKey,Copy(birth));
        }
        foreach(var root in Roots(authoritative))if(Kind(root.Key)=='d'&&!manifests.ContainsKey(root.Key))return Fail(out failure,BootstrapIdentityFailureCode.MissingBirth,root.Key,"Every dynamic root requires an explicit birth manifest, including an exact key match.");
        var mappings=new List<BootstrapIdentityMapping>();var additions=new List<BootstrapIdentityAdd>();var removals=new List<BootstrapIdentityRemove>();var used=new HashSet<string>(StringComparer.Ordinal);
        foreach(var root in Roots(authoritative))
        {
            var hostGroup=authoritative.Groups[root.Key];
            if(loaded.ByKey.TryGetValue(root.Key,out var exact))
            {
                if(exact.RootKey!=exact.Key||!RootCompatible(root,exact))return Fail(out failure,BootstrapIdentityFailureCode.IdentityConflict,root.Key,"Exact key identifies a different root identity.");
                if(SameGroup(hostGroup,loaded.Groups[exact.Key],false))
                {Map(hostGroup,loaded.Groups[exact.Key],BootstrapIdentityMappingKind.Exact,mappings);used.Add(exact.Key);continue;}
                if(!CanCreate(root,manifests,out var replacement))return Fail(out failure,Kind(root.Key)=='s'||Kind(root.Key)=='l'?BootstrapIdentityFailureCode.MissingStatic:BootstrapIdentityFailureCode.MissingBirth,root.Key,"Different nested group requires an explicit complete recreation manifest.");
                Remove(exact.Key,"Replace an explicitly identified incomplete native group.",loaded,used,removals);Create(root,hostGroup,replacement,additions,mappings);continue;
            }
            if(Kind(root.Key)=='s'||Kind(root.Key)=='l')return Fail(out failure,BootstrapIdentityFailureCode.MissingStatic,root.Key,"Missing static or late native identity cannot be guessed or recreated.");
            string previous=null;if(root.PersistentId.Length!=0)loaded.PersistentRoots.TryGetValue(root.PersistentId,out previous);
            if(previous!=null)
            {
                if(used.Contains(previous))return Fail(out failure,BootstrapIdentityFailureCode.DuplicateNativeIdentity,previous,"One loaded native group cannot satisfy multiple canonical roots.");
                var nativeRoot=loaded.ByKey[previous];
                if(Kind(root.Key)=='d'&&Kind(nativeRoot.Key)=='i'&&RootAliasCompatible(root,nativeRoot)&&SameGroup(hostGroup,loaded.Groups[previous],true))
                {Map(hostGroup,loaded.Groups[previous],BootstrapIdentityMappingKind.PersistentAlias,mappings);used.Add(previous);continue;}
            }
            if(!CanCreate(root,manifests,out var birth))return Fail(out failure,BootstrapIdentityFailureCode.MissingBirth,root.Key,"Missing native item has no explicit recreation manifest.");
            if(previous!=null)Remove(previous,"Recreate explicitly identified native birth with canonical complete template.",loaded,used,removals);
            Create(root,hostGroup,birth,additions,mappings);
        }
        foreach(var root in Roots(loaded))
        {
            if(used.Contains(root.Key))continue;
            if(Kind(root.Key)=='s'||Kind(root.Key)=='l')return Fail(out failure,BootstrapIdentityFailureCode.UnknownStatic,root.Key,"Unknown loaded static identity cannot be deleted speculatively.");
            Remove(root.Key,"Loaded native item is absent from authoritative truth.",loaded,used,removals);
        }
        mappings.Sort((a,b)=>string.CompareOrdinal(a.HostKey,b.HostKey));additions.Sort((a,b)=>string.CompareOrdinal(a.RootKey,b.RootKey));removals.Sort((a,b)=>string.CompareOrdinal(a.RootKey,b.RootKey));
        plan=new BootstrapIdentityPlan(mappings,additions,removals);return true;
    }
    static bool ReadCatalog(BootstrapObjectIdentity[] entries,out Catalog catalog,out BootstrapIdentityFailure failure)
    {
        catalog=new Catalog();failure=default(BootstrapIdentityFailure);var hashes=new Dictionary<uint,string>();var native=new HashSet<string>(StringComparer.Ordinal);var canonicalPaths=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in entries)
        {
            if(!Key(item.Key)||!Key(item.RootKey)||!Text(item.ParentKey,true)||item.ParentKey.Length!=0&&!Key(item.ParentKey)||!Path(item.ChildPath,true)||!Text(item.PersistentId,true)||!Text(item.TemplateIdentity,true))return Fail(out failure,BootstrapIdentityFailureCode.InvalidKey,item.Key,"Malformed or unbounded identity fields.");
            if(item.Hash==0||item.Hash!=Fnv.Hash32(item.Key))return Fail(out failure,BootstrapIdentityFailureCode.InvalidHash,item.Key,"Supplied hash must be the exact native key hash.");
            if(catalog.ByKey.ContainsKey(item.Key))return Fail(out failure,BootstrapIdentityFailureCode.DuplicateKey,item.Key,"Duplicate catalog key.");
            if(hashes.TryGetValue(item.Hash,out var previous)&&previous!=item.Key)return Fail(out failure,BootstrapIdentityFailureCode.HashCollision,item.Key,"Different keys share a network hash.");
            hashes[item.Hash]=item.Key;catalog.ByKey.Add(item.Key,item);
            if(!catalog.Groups.TryGetValue(item.RootKey,out var group)){group=new List<BootstrapObjectIdentity>();catalog.Groups.Add(item.RootKey,group);}group.Add(item);
        }
        foreach(var item in entries)
        {
            if(!catalog.ByKey.TryGetValue(item.RootKey,out var root)||root.Key!=root.RootKey||root.ParentKey.Length!=0||root.ChildPath.Length!=0)return Fail(out failure,BootstrapIdentityFailureCode.ParentInconsistent,item.Key,"Explicit root is absent or not a canonical root.");
            if(item.PersistentId!=root.PersistentId||item.TemplateIdentity!=root.TemplateIdentity||item.BirthToken!=root.BirthToken)return Fail(out failure,BootstrapIdentityFailureCode.ParentInconsistent,item.Key,"Nested identity must inherit the same root proof.");
            if(item.Key==root.Key)
            {
                if(item.ParentKey.Length!=0||item.ChildPath.Length!=0)return Fail(out failure,BootstrapIdentityFailureCode.ParentInconsistent,item.Key,"Root has a parent or child path.");
                if(Kind(item.Key)=='i'&&(item.PersistentId.Length==0||item.Key.Substring(2)!=item.PersistentId))return Fail(out failure,BootstrapIdentityFailureCode.InvalidKey,item.Key,"Native item root must expose its exact persistent ID.");
                if(item.PersistentId.Length!=0&&!catalog.PersistentRoots.TryAddCompat(item.PersistentId,item.Key))return Fail(out failure,BootstrapIdentityFailureCode.DuplicateNativeIdentity,item.Key,"Persistent root ID is ambiguous.");
            }
            else
            {
                if(item.ChildPath.Length==0||item.ParentKey.Length==0||!catalog.ByKey.TryGetValue(item.ParentKey,out var parent)||parent.RootKey!=root.Key||parent.ChildPath.Length>=item.ChildPath.Length||parent.ChildPath.Length!=0&&!item.ChildPath.StartsWith(parent.ChildPath+"/",StringComparison.Ordinal))return Fail(out failure,BootstrapIdentityFailureCode.ParentInconsistent,item.Key,"Nested parent is missing, cyclic, unrelated or outside canonical path.");
            }
            if(Kind(root.Key)=='d')
            {
                if(!uint.TryParse(root.Key.Substring(2),NumberStyles.None,CultureInfo.InvariantCulture,out var token)||token==0||root.Key!="d:"+token.ToString(CultureInfo.InvariantCulture)||item.BirthToken!=token||item.TemplateIdentity.Length==0||item.Key!=(item.ChildPath.Length==0?root.Key:root.Key+"/"+item.ChildPath))return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,item.Key,"Dynamic key/token/template/child path are inconsistent.");
            }
            else if(Kind(item.Key)=='d'||item.BirthToken!=0)return Fail(out failure,BootstrapIdentityFailureCode.InvalidBirth,item.Key,"Dynamic child cannot belong to a native root.");
            if(!canonicalPaths.Add(item.RootKey+"\0"+item.ChildPath))return Fail(out failure,BootstrapIdentityFailureCode.ParentInconsistent,item.Key,"Duplicate canonical child path within one explicit root.");
            if(item.PersistentId.Length!=0&&!native.Add(item.PersistentId+"\0"+item.ChildPath))return Fail(out failure,BootstrapIdentityFailureCode.DuplicateNativeIdentity,item.Key,"Duplicate native persistent ID and canonical child path.");
        }
        foreach(var group in catalog.Groups.Values)group.Sort((a,b)=>a.ChildPath.Length==b.ChildPath.Length?string.CompareOrdinal(a.ChildPath,b.ChildPath):a.ChildPath.Length.CompareTo(b.ChildPath.Length));return true;
    }
    static bool RootCompatible(BootstrapObjectIdentity a,BootstrapObjectIdentity b)=>a.PersistentId==b.PersistentId&&a.BirthToken==b.BirthToken&&a.TemplateIdentity==b.TemplateIdentity;
    static bool RootAliasCompatible(BootstrapObjectIdentity a,BootstrapObjectIdentity b)=>a.PersistentId.Length!=0&&a.PersistentId==b.PersistentId&&a.TemplateIdentity==b.TemplateIdentity;
    static bool SameGroup(List<BootstrapObjectIdentity> host,List<BootstrapObjectIdentity> loaded,bool alias)
    {
        if(host.Count!=loaded.Count)return false;var paths=new Dictionary<string,BootstrapObjectIdentity>(StringComparer.Ordinal);foreach(var item in loaded)if(paths.ContainsKey(item.ChildPath))return false;else paths.Add(item.ChildPath,item);
        var hostByKey=new Dictionary<string,BootstrapObjectIdentity>(StringComparer.Ordinal);var clientByKey=new Dictionary<string,BootstrapObjectIdentity>(StringComparer.Ordinal);foreach(var item in host)hostByKey[item.Key]=item;foreach(var item in loaded)clientByKey[item.Key]=item;
        foreach(var item in host)
        {
            if(!paths.TryGetValue(item.ChildPath,out var other)||!alias&&item.Key!=other.Key||item.PersistentId!=other.PersistentId||item.TemplateIdentity!=other.TemplateIdentity)return false;
            var parent=item.ParentKey.Length==0?"":hostByKey[item.ParentKey].ChildPath;var otherParent=other.ParentKey.Length==0?"":clientByKey[other.ParentKey].ChildPath;if(parent!=otherParent)return false;
        }
        return true;
    }
    static bool CanCreate(BootstrapObjectIdentity root,Dictionary<string,BootstrapBirthManifest> manifests,out BootstrapBirthManifest birth)
    {birth=default(BootstrapBirthManifest);return Kind(root.Key)!='s'&&Kind(root.Key)!='l'&&manifests.TryGetValue(root.Key,out birth);}
    static void Map(List<BootstrapObjectIdentity> host,List<BootstrapObjectIdentity> loaded,BootstrapIdentityMappingKind kind,List<BootstrapIdentityMapping> mapping)
    {var paths=new Dictionary<string,BootstrapObjectIdentity>(StringComparer.Ordinal);foreach(var item in loaded)paths[item.ChildPath]=item;foreach(var item in host){var target=paths[item.ChildPath];mapping.Add(new BootstrapIdentityMapping{HostKey=item.Key,HostHash=item.Hash,ClientKey=target.Key,ClientHash=target.Hash,Kind=kind});}}
    static void Create(BootstrapObjectIdentity root,List<BootstrapObjectIdentity> group,BootstrapBirthManifest birth,List<BootstrapIdentityAdd> additions,List<BootstrapIdentityMapping> mapping)
    {additions.Add(new BootstrapIdentityAdd{RootKey=root.Key,Manifest=Copy(birth),Objects=group.ToArray()});foreach(var item in group)mapping.Add(new BootstrapIdentityMapping{HostKey=item.Key,HostHash=item.Hash,ClientKey=item.Key,ClientHash=item.Hash,Kind=BootstrapIdentityMappingKind.Recreated});}
    static void Remove(string root,string reason,Catalog catalog,HashSet<string> used,List<BootstrapIdentityRemove> removals)
    {if(!used.Add(root))return;removals.Add(new BootstrapIdentityRemove{RootKey=root,Reason=reason,Objects=catalog.Groups[root].ToArray()});}
    static BootstrapBirthManifest Copy(BootstrapBirthManifest birth){birth.Children=(BootstrapBirthChild[])birth.Children.Clone();return birth;}
    static List<BootstrapObjectIdentity> Roots(Catalog catalog){var roots=new List<BootstrapObjectIdentity>();foreach(var item in catalog.ByKey.Values)if(item.Key==item.RootKey)roots.Add(item);roots.Sort((a,b)=>string.CompareOrdinal(a.Key,b.Key));return roots;}
    static char Kind(string key)=>key[0];
    static bool Key(string key)=>Text(key,false)&&key.Length>2&&key[1]==':'&&(key[0]=='s'||key[0]=='l'||key[0]=='i'||key[0]=='d');
    static bool Text(string value,bool empty){if(value==null||value.Length>MaxString||!empty&&value.Length==0)return false;foreach(char c in value)if(char.IsControl(c))return false;return true;}
    static bool Path(string path,bool empty)
    {if(!Text(path,empty))return false;if(path.Length==0)return empty;if(path[0]=='/'||path[path.Length-1]=='/'||path.IndexOf('\\')>=0)return false;foreach(var part in path.Split('/'))if(part.Length==0||part=="."||part=="..")return false;return true;}
    static bool Fail(out BootstrapIdentityFailure failure,BootstrapIdentityFailureCode code,string key,string reason){failure=new BootstrapIdentityFailure{Code=code,Key=key??"",Reason=reason};return false;}
    static bool TryAddCompat(this Dictionary<string,string> dictionary,string key,string value){if(dictionary.ContainsKey(key))return false;dictionary.Add(key,value);return true;}
}
