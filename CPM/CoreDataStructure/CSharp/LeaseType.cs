namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 租借类型（LeaseType）。
///
/// 租借是 CPM 中授予某个进程对共享内存数据区块进行访问（读写）的权限。
/// 此枚举用于标识租借所授予的访问权限类型，存储在租借控制块中。
/// </summary>
public enum LeaseType : int
{
    /// <summary>读租借：仅允许持有者对数据区块进行读取操作。</summary>
    Read = 0,

    /// <summary>写租借：允许持有者对数据区块进行读取和写入操作。</summary>
    Write = 1
}