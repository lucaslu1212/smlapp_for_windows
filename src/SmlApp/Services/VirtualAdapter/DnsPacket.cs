using System.Buffers.Binary;
using System.Text;

namespace SmlApp.Services.VirtualAdapter;

/// <summary>
/// DNS 报文的最小实现：解析查询域名、构造「域名被拦截」的应答。
/// 虚拟网卡接管 DNS 后，命中策略的域名会被解析到 0.0.0.0（或返回 NXDOMAIN），
/// 浏览器因此无法建立连接，从而在不做 TLS 解密的前提下实现网页管控。
/// </summary>
public static class DnsPacket
{
    public const int HeaderLength = 12;
    public const ushort TypeA = 1;
    public const ushort TypeAaaa = 28;
    public const ushort ClassIn = 1;

    public ref struct QueryInfo
    {
        public ushort Id;
        public ushort Flags;
        public ushort QType;
        public ushort QClass;
        public string Name;
        public int QuestionLength;
    }

    /// <summary>解析查询报文的第一个问题。只处理标准查询，忽略压缩指针。</summary>
    public static bool TryParseQuery(ReadOnlySpan<byte> dns, out QueryInfo info)
    {
        info = default;
        if (dns.Length < HeaderLength + 5) return false;

        var flags = BinaryPrimitives.ReadUInt16BigEndian(dns[2..]);
        if ((flags & 0x8000) != 0) return false;      // QR=1，已是应答
        if ((flags & 0x7800) != 0) return false;      // 非标准查询

        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(dns[4..]);
        if (qdCount < 1) return false;

        var offset = HeaderLength;
        var name = new StringBuilder(64);

        while (offset < dns.Length)
        {
            var length = dns[offset];
            if (length == 0)
            {
                offset++;
                break;
            }

            if ((length & 0xC0) != 0) return false; // 查询段不应出现压缩指针
            if (offset + 1 + length > dns.Length) return false;
            if (name.Length > 0) name.Append('.');

            name.Append(Encoding.ASCII.GetString(dns.Slice(offset + 1, length)));
            offset += 1 + length;

            if (name.Length > 253) return false;
        }

        if (name.Length == 0) return false;
        if (offset + 4 > dns.Length) return false;

        info = new QueryInfo
        {
            Id = BinaryPrimitives.ReadUInt16BigEndian(dns),
            Flags = flags,
            QType = BinaryPrimitives.ReadUInt16BigEndian(dns[offset..]),
            QClass = BinaryPrimitives.ReadUInt16BigEndian(dns[(offset + 2)..]),
            Name = name.ToString().TrimEnd('.'),
            QuestionLength = offset + 4 - HeaderLength,
        };
        return true;
    }

    /// <summary>
    /// 构造拦截应答。A 查询返回 0.0.0.0；其他类型返回 NOERROR 且无答案（等同「查不到」）。
    /// </summary>
    public static byte[] BuildBlockResponse(ReadOnlySpan<byte> query, in QueryInfo info)
    {
        var question = query.Slice(HeaderLength, info.QuestionLength);
        var isA = info.QType == TypeA && info.QClass == ClassIn;

        var answerLength = isA ? 16 : 0; // name(2) + type(2) + class(2) + ttl(4) + rdlen(2) + rdata(4)
        var response = new byte[HeaderLength + info.QuestionLength + answerLength];

        BinaryPrimitives.WriteUInt16BigEndian(response, info.Id);

        // QR=1, OPCODE=0, AA=0, TC=0, RD=原值, RA=1, RCODE=0
        var flags = (ushort)(0x8000 | 0x0080 | (info.Flags & 0x0100));
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), flags);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4), 1); // QDCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6), (ushort)(isA ? 1 : 0)); // ANCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(8), 0);  // NSCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(10), 0); // ARCOUNT

        question.CopyTo(response.AsSpan(HeaderLength));

        if (!isA) return response;

        var answer = response.AsSpan(HeaderLength + info.QuestionLength);
        BinaryPrimitives.WriteUInt16BigEndian(answer, 0xC00C);   // 指向 offset 12 的域名
        BinaryPrimitives.WriteUInt16BigEndian(answer[2..], TypeA);
        BinaryPrimitives.WriteUInt16BigEndian(answer[4..], ClassIn);
        BinaryPrimitives.WriteUInt32BigEndian(answer[6..], 60);  // TTL 60 秒
        BinaryPrimitives.WriteUInt16BigEndian(answer[10..], 4);
        answer[12] = 0;
        answer[13] = 0;
        answer[14] = 0;
        answer[15] = 0;

        return response;
    }
}
