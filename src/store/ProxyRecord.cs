namespace Mrdp.Store
{
    // One saved proxy. Like ConnectionRecord, the text fields are `v2:`-encrypted on disk and always held
    // decrypted in memory.
    public sealed class ProxyRecord
    {
        public const int KindSocks5 = 0, KindHttp = 1;

        public long Id;
        public string Name = "";
        public int Kind = KindSocks5;
        public string Host = "";
        public int Port = 1080;
        public string Username = "";
        public string Password = "";

        public static string KindName(int k) => k == KindHttp ? "HTTP" : "SOCKS5";

        // One-line label for the pickers / list ("公司跳板  SOCKS5 10.0.0.1:1080").
        public string Display
        {
            get
            {
                string n = string.IsNullOrEmpty(Name) ? "(未命名)" : Name;
                return n + "  " + KindName(Kind) + " " + Host + ":" + Port;
            }
        }

        public ProxyRecord Clone()
        {
            return new ProxyRecord
            {
                Id = Id, Name = Name, Kind = Kind, Host = Host, Port = Port,
                Username = Username, Password = Password
            };
        }
    }
}
