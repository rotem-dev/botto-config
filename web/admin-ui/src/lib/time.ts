import { format } from 'date-fns';

/** Local time for reading; the exact UTC time for support (owner answer Q9 A). */
export const localTime = (iso: string) => format(new Date(iso), 'yyyy-MM-dd HH:mm');
export const utcTime = (iso: string) => `${new Date(iso).toISOString().slice(0, 19).replace('T', ' ')} UTC`;
/** "UTC+02:00": the offset of this browser now. */
export const localOffset = () => `UTC${format(new Date(), 'xxx')}`;
