namespace Stonk.Core.Models;

public enum OrderType
{
    /// <summary>지정가 주문 (KIS ORD_DVSN = "00")</summary>
    Limit = 0,

    /// <summary>시장가 주문 (KIS ORD_DVSN = "01")</summary>
    Market = 1
}
